using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace MemoryScanner.Core.Disassembly;

/// <summary>How control leaves one block for another.</summary>
public enum EdgeKind
{
    /// <summary>A conditional jump that was taken (condition true).</summary>
    Taken,
    /// <summary>A conditional jump that wasn't taken: execution falls through to the next block.</summary>
    NotTaken,
    /// <summary>An unconditional jump, or simply running on into the next block.</summary>
    Always
}

public sealed record GraphLine(ulong Address, string Text, string Comment)
{
    public string AddressText => $"{Address:X}";
}

public sealed record GraphPoint(double X, double Y);

/// <summary>A basic block: instructions that always run together, top to bottom, with one way in.</summary>
public sealed class GraphBlock
{
    public required ulong Start { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<GraphLine> Lines { get; init; }
    /// <summary>How the block ends, in plain words, such as "returns" or "jumps to sub_140001234".</summary>
    public required string Exit { get; init; }
    public bool IsEntry { get; init; }
    public int Layer { get; internal set; }
    public double X { get; internal set; }
    public double Y { get; internal set; }
    public double Width { get; internal set; }
    public double Height { get; internal set; }
    public string StartText => $"0x{Start:X}";
}

public sealed record GraphEdge(ulong From, ulong To, EdgeKind Kind, bool IsLoop, IReadOnlyList<GraphPoint> Points)
{
    public string Meaning => Kind switch
    {
        EdgeKind.Taken => IsLoop ? "Jump back when the condition is true (a loop)" : "Jump when the condition is true",
        EdgeKind.NotTaken => "Continue here when the condition is false",
        _ => IsLoop ? "Jump back (a loop)" : "Always continues here"
    };
}

/// <summary>Sizes used to lay out the graph. The app draws text with a monospace font of this size.</summary>
public sealed record GraphMetrics(double CharWidth = 7.0, double LineHeight = 16, double Padding = 8, double LayerGap = 56, double BlockGap = 36, int MaxLineChars = 64);

/// <summary>A function drawn as basic blocks and arrows, laid out top to bottom like IDA's graph view.</summary>
public sealed class FunctionGraph
{
    public const int MaxBlocks = 400;
    public const int MaxInstructions = 4000;

    public required ulong Function { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<GraphBlock> Blocks { get; init; }
    public required IReadOnlyList<GraphEdge> Edges { get; init; }
    public double Width { get; internal set; }
    public double Height { get; internal set; }
    public bool Truncated { get; init; }
    public int InstructionCount => Blocks.Sum(block => block.Lines.Count);
    public int LoopCount => Edges.Count(edge => edge.IsLoop);

    public GraphBlock? BlockContaining(ulong address) =>
        Blocks.FirstOrDefault(block => block.Lines.Any(line => line.Address == address));

    public string Summary =>
        $"{Name}: {Blocks.Count} block{(Blocks.Count == 1 ? "" : "s")}, {InstructionCount} instructions, " +
        $"{Edges.Count(e => e.Kind == EdgeKind.Taken)} conditional branch{(Edges.Count(e => e.Kind == EdgeKind.Taken) == 1 ? "" : "es")}" +
        (LoopCount > 0 ? $", {LoopCount} loop{(LoopCount == 1 ? "" : "s")}" : "") + (Truncated ? " (graph cut short: function is very large)" : "");
}

public sealed partial class CodeAnalysis
{
    /// <summary>Builds the control-flow graph of the function that contains the address.</summary>
    public FunctionGraph Graph(ulong address, GraphMetrics? metrics = null)
    {
        metrics ??= new GraphMetrics();
        if (!Image.IsCode(address)) throw new ArgumentException("Pick an address inside code to see its graph.");
        var function = IsFunction(address) ? address : FunctionContaining(address) ?? address;

        // 1. Walk every path through the function and note where blocks begin.
        var instructions = new SortedDictionary<ulong, Instruction>();
        var leaders = new HashSet<ulong> { function };
        var pending = new Stack<ulong>();
        pending.Push(function);
        var truncated = false;
        while (pending.Count > 0)
        {
            var at = pending.Pop();
            if (instructions.ContainsKey(at)) continue;
            var available = Image.Available(at);
            var offset = Image.FileOffset(at);
            if (available <= 0 || offset < 0 || !Image.IsCode(at)) continue;
            var decoder = Decoder.Create(Image.Bitness, new ByteArrayCodeReader(Image.Raw, offset, available), at);
            while (decoder.IP < at + (ulong)available)
            {
                if (instructions.ContainsKey(decoder.IP)) { leaders.Add(decoder.IP); break; }
                if (instructions.Count >= MaxInstructionsPerGraph) { truncated = true; break; }
                decoder.Decode(out var instruction);
                if (instruction.IsInvalid) break;
                instructions[instruction.IP] = instruction;
                var target = NearTarget(instruction);
                var stop = false;
                switch (instruction.FlowControl)
                {
                    case FlowControl.ConditionalBranch:
                        if (target is ulong branch && Image.IsCode(branch)) { leaders.Add(branch); pending.Push(branch); }
                        leaders.Add(instruction.NextIP);
                        pending.Push(instruction.NextIP);
                        stop = true;
                        break;
                    case FlowControl.UnconditionalBranch:
                        if (target is ulong jump && Image.IsCode(jump) && (jump == function || !_functions.ContainsKey(jump)))
                        {
                            leaders.Add(jump);
                            pending.Push(jump);
                        }
                        stop = true;
                        break;
                    case FlowControl.IndirectBranch:
                    case FlowControl.Return:
                    case FlowControl.Exception:
                        stop = true;
                        break;
                    case FlowControl.Interrupt:
                        stop = instruction.Mnemonic is Mnemonic.Int3 or Mnemonic.Int1 || (instruction.Mnemonic == Mnemonic.Int && instruction.Immediate8 == 0x29);
                        break;
                }
                if (stop) break;
            }
            if (truncated) break;
        }

        // 2. Cut the instructions into blocks and connect them.
        var formatter = new IntelFormatter(new NameResolver(this));
        formatter.Options.UppercaseHex = true;
        formatter.Options.FirstOperandCharIndex = 8;
        formatter.Options.SpaceAfterOperandSeparator = true;
        var output = new StringOutput();
        var blocks = new Dictionary<ulong, GraphBlock>();
        var links = new List<(ulong From, ulong To, EdgeKind Kind)>();
        foreach (var leader in leaders.Where(instructions.ContainsKey).Order())
        {
            if (blocks.Count >= FunctionGraph.MaxBlocks) { truncated = true; break; }
            var lines = new List<GraphLine>();
            var at = leader;
            string exit;
            while (true)
            {
                var instruction = instructions[at];
                formatter.Format(instruction, output);
                lines.Add(new(at, output.ToStringAndReset(), AutoComment(at, instruction)));
                var next = instruction.NextIP;
                var target = NearTarget(instruction);
                var flow = instruction.FlowControl;
                if (flow == FlowControl.ConditionalBranch)
                {
                    if (target is ulong t && instructions.ContainsKey(t)) links.Add((leader, t, EdgeKind.Taken));
                    if (instructions.ContainsKey(next)) links.Add((leader, next, EdgeKind.NotTaken));
                    exit = "branches on a condition";
                    break;
                }
                if (flow == FlowControl.UnconditionalBranch)
                {
                    if (target is ulong t && instructions.ContainsKey(t) && (t == function || !_functions.ContainsKey(t)))
                    {
                        links.Add((leader, t, EdgeKind.Always));
                        exit = "jumps";
                    }
                    else exit = target is ulong outside ? $"jumps to {NameOf(outside) ?? $"0x{outside:X}"} (leaves the function)" : "jumps elsewhere";
                    break;
                }
                if (flow is FlowControl.Return) { exit = "returns to the caller"; break; }
                if (flow is FlowControl.IndirectBranch) { exit = "jumps through a table or register (switch or tail call)"; break; }
                if (flow is FlowControl.Exception or FlowControl.Interrupt && !instructions.ContainsKey(next)) { exit = "stops (trap or crash)"; break; }
                if (!instructions.ContainsKey(next)) { exit = "ends"; break; }
                if (leaders.Contains(next)) { links.Add((leader, next, EdgeKind.Always)); exit = "continues"; break; }
                at = next;
            }
            blocks[leader] = new GraphBlock
            {
                Start = leader,
                Title = leader == function ? $"{NameOf(function) ?? $"sub_{function:X}"}" : NameOf(leader) ?? $"loc_{leader:X}",
                Lines = lines,
                Exit = exit,
                IsEntry = leader == function,
            };
        }

        if (blocks.Count == 0) throw new ArgumentException("No instructions could be decoded at this address, so there's nothing to graph.");
        var edges = links.Where(link => blocks.ContainsKey(link.From) && blocks.ContainsKey(link.To)).Distinct().ToList();
        return Layout(function, blocks, edges, metrics, truncated);
    }

    private const int MaxInstructionsPerGraph = FunctionGraph.MaxInstructions;

    private FunctionGraph Layout(ulong function, Dictionary<ulong, GraphBlock> blocks,
        List<(ulong From, ulong To, EdgeKind Kind)> links, GraphMetrics metrics, bool truncated)
    {
        var successors = blocks.Keys.ToDictionary(key => key, _ => new List<ulong>());
        foreach (var (from, to, _) in links) successors[from].Add(to);

        // Loops: an edge back to a block that's still on the depth-first path.
        var loops = new HashSet<(ulong, ulong)>();
        var state = new Dictionary<ulong, int>();
        var order = new List<ulong>();
        void Visit(ulong node)
        {
            var stack = new Stack<(ulong Node, int Next)>();
            stack.Push((node, 0));
            state[node] = 1;
            while (stack.Count > 0)
            {
                var (current, next) = stack.Pop();
                var list = successors[current];
                if (next < list.Count)
                {
                    stack.Push((current, next + 1));
                    var child = list[next];
                    var seen = state.GetValueOrDefault(child);
                    if (seen == 1) loops.Add((current, child));
                    else if (seen == 0) { state[child] = 1; stack.Push((child, 0)); }
                }
                else
                {
                    state[current] = 2;
                    order.Add(current);
                }
            }
        }
        if (blocks.ContainsKey(function)) Visit(function);
        foreach (var key in blocks.Keys.Order()) if (state.GetValueOrDefault(key) == 0) Visit(key);
        order.Reverse(); // reverse post-order: a topological order once loops are ignored

        // Layers: longest path from the entry, ignoring loops, so code flows downward.
        foreach (var block in blocks.Values) block.Layer = 0;
        foreach (var node in order)
            foreach (var child in successors[node])
                if (!loops.Contains((node, child)))
                    blocks[child].Layer = Math.Max(blocks[child].Layer, blocks[node].Layer + 1);

        // Block sizes from their text.
        foreach (var block in blocks.Values)
        {
            var longest = Math.Max(block.Title.Length + 2, block.Lines.Max(line => Math.Min(metrics.MaxLineChars, LineText(line).Length)));
            block.Width = Math.Ceiling(longest * metrics.CharWidth + metrics.Padding * 2);
            block.Height = Math.Ceiling((block.Lines.Count + 1) * metrics.LineHeight + metrics.Padding * 2);
        }

        // Order each layer by where its parents sit, then center the layers.
        var layers = blocks.Values.GroupBy(block => block.Layer).OrderBy(group => group.Key)
            .Select(group => group.OrderBy(block => block.Start).ToList()).ToList();
        var predecessors = blocks.Keys.ToDictionary(key => key, _ => new List<ulong>());
        foreach (var (from, to, _) in links) if (!loops.Contains((from, to))) predecessors[to].Add(from);
        var position = new Dictionary<ulong, double>();
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var layer in layers)
            {
                for (var index = 0; index < layer.Count; index++) position.TryAdd(layer[index].Start, index);
                var sorted = layer.Select(block =>
                    {
                        var parents = predecessors[block.Start].Where(position.ContainsKey).ToList();
                        return (Block: block, Key: parents.Count == 0 ? position[block.Start] : parents.Average(p => position[p]));
                    })
                    .OrderBy(item => item.Key).ThenBy(item => item.Block.Start).Select(item => item.Block).ToList();
                layer.Clear();
                layer.AddRange(sorted);
                for (var index = 0; index < layer.Count; index++) position[layer[index].Start] = index;
            }
        }

        var widest = layers.Max(layer => layer.Sum(block => block.Width) + metrics.BlockGap * (layer.Count - 1));
        var margin = 24.0;
        var y = margin;
        foreach (var layer in layers)
        {
            var span = layer.Sum(block => block.Width) + metrics.BlockGap * (layer.Count - 1);
            var x = margin + (widest - span) / 2;
            foreach (var block in layer)
            {
                block.X = x;
                block.Y = y;
                x += block.Width + metrics.BlockGap;
            }
            y += layer.Max(block => block.Height) + metrics.LayerGap;
        }

        // Arrows: straight down into the next layer, loops around the right side.
        var edges = new List<GraphEdge>();
        var incoming = new Dictionary<ulong, int>();
        var outgoing = new Dictionary<ulong, int>();
        var loopLane = 0;
        var right = blocks.Values.Max(block => block.X + block.Width);
        foreach (var (from, to, kind) in links.OrderBy(link => blocks[link.From].Layer).ThenBy(link => link.Kind))
        {
            var source = blocks[from];
            var target = blocks[to];
            var outIndex = outgoing[from] = outgoing.GetValueOrDefault(from) + 1;
            var inIndex = incoming[to] = incoming.GetValueOrDefault(to) + 1;
            var sx = source.X + source.Width * (kind == EdgeKind.Taken ? 0.7 : kind == EdgeKind.NotTaken ? 0.3 : 0.5);
            var sy = source.Y + source.Height;
            var tx = target.X + Math.Min(target.Width - 12, 12 + inIndex * 14);
            var ty = target.Y;
            var isLoop = loops.Contains((from, to));
            List<GraphPoint> points;
            if (isLoop)
            {
                var lane = right + 18 + 12 * loopLane++;
                points = [new(sx, sy), new(sx, sy + 10 + outIndex * 4), new(lane, sy + 10 + outIndex * 4), new(lane, ty - 14), new(tx, ty - 14), new(tx, ty)];
            }
            else
            {
                var bend = ty - metrics.LayerGap / 2 + (inIndex - 1) * 5;
                points = [new(sx, sy), new(sx, bend), new(tx, bend), new(tx, ty)];
            }
            edges.Add(new(from, to, kind, isLoop, points));
        }

        return new FunctionGraph
        {
            Function = function,
            Name = NameOf(function) ?? $"sub_{function:X}",
            Blocks = blocks.Values.OrderBy(block => block.Layer).ThenBy(block => block.X).ToList(),
            Edges = edges,
            Truncated = truncated,
            Width = Math.Max(right, blocks.Values.Max(block => block.X + block.Width)) + 24 + 12 * loopLane + margin,
            Height = y - metrics.LayerGap + margin,
        };
    }

    /// <summary>The text of one graph line, as drawn: address, instruction, and comment.</summary>
    public static string LineText(GraphLine line) =>
        line.Comment.Length == 0 ? $"{line.AddressText}  {line.Text}" : $"{line.AddressText}  {line.Text}  ; {line.Comment}";
}
