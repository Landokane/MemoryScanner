const fs = require("node:fs");
const readline = require("node:readline");

async function main() {
  const lines = readline.createInterface({
    input: fs.createReadStream(process.argv[2], { encoding: "utf8" }),
    crlfDelay: Infinity,
  });
  let header;
  let count = 0;
  const preview = [];
  for await (const line of lines) {
    if (header === undefined) {
      header = line;
      if (header !== "File Offset,Address,Module Offset,Current,Previous") {
        throw new Error("Unexpected CSV format.");
      }
      continue;
    }
    const [offset, , moduleOffset, current] = line.split(",");
    count++;
    if (preview.length < 5) preview.push(`${moduleOffset || offset} = ${current}`);
  }
  console.log(`Matches: ${count}`);
  for (const item of preview) console.log(item);
}

main().catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
