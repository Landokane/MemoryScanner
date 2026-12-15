
const fs = require('node:fs');
const path = require('node:path');
const [reference,out] = process.argv.slice(2);
const pattern = /A\((?:'((?:\\.|[^'\\])+)'|(\w+)), "([.#|]+)"\)/g;
const glyphs = new Map();
const symbols = { Arrow: '→', Times: '×', Ellipsis: '…', Down: '↓', Up: '↑' };
for (const [, literal, symbol, spec] of fs.readFileSync(reference, 'utf8').matchAll(pattern)) {
    const character = literal ? literal.replace(/^\\(.)$/, '$1') : symbols[symbol];
    if (character) glyphs.set(character, spec.split('|'));
}
if (glyphs.size < 60) throw new Error('Incomplete PixelKeys glyph data.');
glyphs.set('−', glyphs.get('-'));
for (const ch of 'abcdefghijklmnopqrstuvwxyz') glyphs.set(ch, glyphs.get(ch.toUpperCase()));
const mapped = [...glyphs].sort(([a],[b]) => a.charCodeAt(0) - b.charCodeAt(0));
const em = 896;
const pixel = 128;
const ascent = 768;
const descent = -128;
const height = 640;
const buffer = (...values) => {
    const bytes = Buffer.alloc(values.length * 2);
    values.forEach((value, index) => bytes.writeUInt16BE(value & 0xffff, index * 2));
    return bytes;
};
const dword = value => {
    const bytes = Buffer.alloc(4);
    bytes.writeUInt32BE(value >>> 0);
    return bytes;
};
const pad = bytes => Buffer.concat([bytes, Buffer.alloc((4 - bytes.length % 4) % 4)]);
const chars = [['', glyphs.get('?')], ...mapped];
const glyphData = [];
const metrics = [];
const offsets = [0];
let maxPoints = 0;
let maxContours = 0;
for (const [,rows] of chars) {
    const rectangles = [];
    let width = 0;
    for (const [i,row] of rows.entries()) {
        for (const run of row.matchAll(/#+/g)) {
            const x = run.index * pixel;
            const right = x + run[0].length * pixel;
            const bottom = (4 - i) * pixel;
            rectangles.push([[x,bottom],[x,bottom+pixel],[right,bottom+pixel],[right,bottom]]);
            width = Math.max(width, right);
        }
    }
    const points = rectangles.flat();
    maxPoints = Math.max(maxPoints, points.length);
    maxContours = Math.max(maxContours, rectangles.length);
    let oldX = 0;
    let oldY = 0;
    const xDeltas = [];
    const yDeltas = [];
    for (const [x,y] of points) {
        xDeltas.push(x-oldX);
        yDeltas.push(y-oldY);
        oldX = x;
        oldY = y;
    }
    const body = points.length ? pad(Buffer.concat([
        buffer(rectangles.length, Math.min(...points.map(([x])=>x)), Math.min(...points.map(([,y])=>y)), width, Math.max(...points.map(([,y])=>y))),
        buffer(...rectangles.map((_,i)=>i*4+3),0), Buffer.alloc(points.length,1), buffer(...xDeltas), buffer(...yDeltas)
    ])) : Buffer.alloc(0);
    glyphData.push(body);
    metrics.push(buffer((rows[0].length+1)*pixel, points.length ? Math.min(...points.map(([x])=>x)) : 0));
    offsets.push(offsets.at(-1) + body.length);
}
const table = {};
table.glyf = Buffer.concat(glyphData);
table.loca = Buffer.concat(offsets.map(dword));
table.hmtx = Buffer.concat(metrics);
table.head = Buffer.concat([dword(0x10000), dword(0x10000), dword(0), dword(0x5f0f3cf5), buffer(3,em), Buffer.alloc(16),
                             buffer(0,0,640,height,0,7,2,1,0)]);
table.hhea = Buffer.concat([dword(0x10000), buffer(ascent,descent,0,768,0,0,640,1,0,0,0,0,0,0,0,chars.length)]);
table.maxp = Buffer.concat([dword(0x10000), buffer(chars.length,maxPoints,maxContours,0,0,1,0,0,0,0,0,0,0,0)]);
table.post = Buffer.concat([dword(0x30000),dword(0),buffer(-64,32),Buffer.alloc(20)]);
table['OS/2'] = Buffer.concat([buffer(0,570,400,5,0,512,512,0,128,512,512,0,256,64,320,0), Buffer.alloc(10),
                                dword(1),dword(0),dword(0),dword(0),Buffer.from('NONE'),
                                buffer(0x40,32,0x2212,ascent,descent,0,ascent,-descent)]);
const multi = mapped.map(([ch],i)=>[ch.charCodeAt(0),i+1]);
multi.push([0xffff,0]);
const n = multi.length;
const maxPower = 2 ** Math.floor(Math.log2(n));
const cmap4 = buffer(4,16+n*8,0,n*2,maxPower*2,Math.log2(maxPower),n*2-maxPower*2,
                     ...multi.map(([ch])=>ch),0,...multi.map(([ch])=>ch),
                     ...multi.map(([ch,id])=>id-ch),...multi.map(()=>0));
table.cmap = Buffer.concat([buffer(0,1,3,1),dword(12),cmap4]);
const family = 'PixelKeys Micro';
const strings = [[1,family],[2,'Regular'],[3,family+' Regular 1.0'],[4,family+' Regular'],[5,'Version 1.0'],[6,'PixelKeysMicro-Regular']];
const blobs = strings.map(([,value]) => Buffer.from(value,'utf16le').swap16());
let stringOffset = 0;
const records = strings.map(([id],i) => {
    const record = buffer(3,1,0x409,id,blobs[i].length,stringOffset);
    stringOffset += blobs[i].length;
    return record;
});
table.name = Buffer.concat([buffer(0,strings.length,6+strings.length*12),...records,...blobs]);
function checksum(bytes) {
    let sum = 0;
    const data = pad(bytes);
    for (let i = 0; i < data.length; i += 4) sum = (sum + data.readUInt32BE(i)) >>> 0;
    return sum;
}
const names = Object.keys(table).sort();
const search = 2 ** Math.floor(Math.log2(names.length));
const header = Buffer.concat([dword(0x10000),buffer(names.length,search*16,Math.log2(search),names.length*16-search*16)]);
const indices = [];
let address = header.length + names.length * 16;
let head = 0;
for (const tag of names) {
    const data = table[tag];
    indices.push(Buffer.concat([Buffer.from(tag),dword(checksum(data)),dword(address),dword(data.length)]));
    if (tag === 'head') head = address;
    address += pad(data).length;
}
const font = Buffer.concat([header,...indices,...names.map(tag=>pad(table[tag]))]);
font.writeUInt32BE((0xb1b0afba-checksum(font))>>>0,head+8);
fs.mkdirSync(path.dirname(out),{recursive:true});
fs.writeFileSync(out,font);

