using System.Globalization;

namespace MemoryScanner.Core;

/// <summary>
/// A small arithmetic formula for the Formula comparison, such as <c>value % 10 == 0</c> or <c>value &gt; previous * 2</c>.
/// It is parsed into a tree of delegates once and evaluated per position. It can only do arithmetic on the two
/// numbers it is given: it can't call code, read files, or reach anything else.
/// </summary>
public sealed class ScanFormula
{
    public const int MaxLength = 300;
    private readonly Func<double, double, double> _evaluate;

    private ScanFormula(string text, Func<double, double, double> evaluate, bool usesPrevious)
    {
        Text = text;
        _evaluate = evaluate;
        UsesPrevious = usesPrevious;
    }

    public string Text { get; }

    /// <summary>True when the formula mentions <c>previous</c>, so it needs an earlier capture.</summary>
    public bool UsesPrevious { get; }

    /// <summary>True when the formula's result is non-zero (comparisons give 1 for true and 0 for false).</summary>
    public bool IsTrue(double value, double previous)
    {
        var result = _evaluate(value, previous);
        return !double.IsNaN(result) && result != 0;
    }

    public double Evaluate(double value, double previous = 0) => _evaluate(value, previous);

    public const string Help = "Use value for the number at each position and previous for the number in the earlier capture (Next Scan only). " +
        "Operators: + - * / %, comparisons == != < <= > >=, and/or/not (also && || !), and parentheses. " +
        "Functions: abs, min, max, floor, ceil, round, sqrt. Numbers can be decimal or 0x hexadecimal. " +
        "Examples: value % 10 == 0 · value > 100 and value < 5000 · value == previous * 2.";

    public static ScanFormula Parse(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("Type a formula, such as value % 10 == 0.");
        if (text.Length > MaxLength) throw new ArgumentException($"Keep the formula under {MaxLength} characters.");
        var parser = new Parser(text);
        var evaluate = parser.ParseAll();
        return new ScanFormula(text, evaluate, parser.UsesPrevious);
    }

    private sealed class Parser(string text)
    {
        private int _at;
        private int _depth;
        public bool UsesPrevious { get; private set; }

        public Func<double, double, double> ParseAll()
        {
            var result = Or();
            Skip();
            if (_at < text.Length) throw Error($"Unexpected \"{text[_at]}\"");
            return result;
        }

        private ArgumentException Error(string message) =>
            new($"{message} at character {_at + 1} of the formula. {Hint}");

        private const string Hint = "Example: value % 10 == 0";

        private void Skip()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at])) _at++;
        }

        private bool Take(string symbol)
        {
            Skip();
            if (string.CompareOrdinal(text, _at, symbol, 0, symbol.Length) != 0) return false;
            // A word such as "and" must not be the start of a longer word.
            if (char.IsLetter(symbol[0]) && _at + symbol.Length < text.Length && char.IsLetterOrDigit(text[_at + symbol.Length])) return false;
            _at += symbol.Length;
            return true;
        }

        private static double Truth(bool value) => value ? 1 : 0;

        private Func<double, double, double> Or()
        {
            var left = And();
            while (Take("||") || TakeWord("or"))
            {
                var a = left; var b = And();
                left = (v, p) => Truth(a(v, p) != 0 || b(v, p) != 0);
            }
            return left;
        }

        private Func<double, double, double> And()
        {
            var left = Not();
            while (Take("&&") || TakeWord("and"))
            {
                var a = left; var b = Not();
                left = (v, p) => Truth(a(v, p) != 0 && b(v, p) != 0);
            }
            return left;
        }

        private Func<double, double, double> Not()
        {
            if (TakeWord("not") || TakeBang())
            {
                var inner = Not();
                return (v, p) => Truth(inner(v, p) == 0);
            }
            return Compare();
        }

        private bool TakeWord(string word) => Take(word);

        private bool TakeBang()
        {
            Skip();
            if (_at < text.Length && text[_at] == '!' && (_at + 1 >= text.Length || text[_at + 1] != '='))
            {
                _at++;
                return true;
            }
            return false;
        }

        private Func<double, double, double> Compare()
        {
            var left = Add();
            Func<double, double, bool>? op = null;
            if (Take("==")) op = (a, b) => a == b;
            else if (Take("!=") || Take("<>")) op = (a, b) => a != b;
            else if (Take("<=")) op = (a, b) => a <= b;
            else if (Take(">=")) op = (a, b) => a >= b;
            else if (Take("<")) op = (a, b) => a < b;
            else if (Take(">")) op = (a, b) => a > b;
            else if (Take("=")) op = (a, b) => a == b;
            if (op is null) return left;
            var right = Add();
            var l = left;
            return (v, p) => Truth(op(l(v, p), right(v, p)));
        }

        private Func<double, double, double> Add()
        {
            var left = Multiply();
            while (true)
            {
                if (Take("+")) { var a = left; var b = Multiply(); left = (v, p) => a(v, p) + b(v, p); }
                else if (Take("-")) { var a = left; var b = Multiply(); left = (v, p) => a(v, p) - b(v, p); }
                else return left;
            }
        }

        private Func<double, double, double> Multiply()
        {
            var left = Unary();
            while (true)
            {
                if (Take("*")) { var a = left; var b = Unary(); left = (v, p) => a(v, p) * b(v, p); }
                else if (Take("/")) { var a = left; var b = Unary(); left = (v, p) => a(v, p) / b(v, p); }
                else if (Take("%")) { var a = left; var b = Unary(); left = (v, p) => Remainder(a(v, p), b(v, p)); }
                else return left;
            }
        }

        /// <summary>Remainder with the sign of the left side (like C); "x % 0" never matches.</summary>
        private static double Remainder(double a, double b) => b == 0 ? double.NaN : a % b;

        private Func<double, double, double> Unary()
        {
            if (Take("-")) { var inner = Unary(); return (v, p) => -inner(v, p); }
            if (Take("+")) return Unary();
            return Primary();
        }

        private Func<double, double, double> Primary()
        {
            Skip();
            if (_at >= text.Length) throw Error("The formula ends too early");
            if (Take("("))
            {
                if (++_depth > 40) throw Error("Too many parentheses");
                var inner = Or();
                if (!Take(")")) throw Error("Missing \")\"");
                _depth--;
                return inner;
            }
            var c = text[_at];
            if (char.IsDigit(c) || c == '.') return Number();
            if (char.IsLetter(c) || c == '_') return Name();
            throw Error($"Unexpected \"{c}\"");
        }

        private Func<double, double, double> Number()
        {
            var start = _at;
            double number;
            if (text[_at] == '0' && _at + 1 < text.Length && text[_at + 1] is 'x' or 'X')
            {
                _at += 2;
                var digits = _at;
                while (_at < text.Length && Uri.IsHexDigit(text[_at])) _at++;
                if (!ulong.TryParse(text.AsSpan(digits, _at - digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
                    throw Error("Invalid hexadecimal number");
                number = hex;
            }
            else
            {
                while (_at < text.Length && (char.IsDigit(text[_at]) || text[_at] == '.')) _at++;
                if (_at < text.Length && text[_at] is 'e' or 'E')
                {
                    _at++;
                    if (_at < text.Length && text[_at] is '+' or '-') _at++;
                    while (_at < text.Length && char.IsDigit(text[_at])) _at++;
                }
                if (!double.TryParse(text.AsSpan(start, _at - start), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                    throw Error("Invalid number");
            }
            var constant = number;
            return (_, _) => constant;
        }

        private Func<double, double, double> Name()
        {
            var start = _at;
            while (_at < text.Length && (char.IsLetterOrDigit(text[_at]) || text[_at] == '_')) _at++;
            var name = text[start.._at].ToLowerInvariant();
            switch (name)
            {
                case "value" or "v" or "x" or "current":
                    return (v, _) => v;
                case "previous" or "prev" or "old" or "p":
                    UsesPrevious = true;
                    return (_, p) => p;
                case "true": return (_, _) => 1;
                case "false": return (_, _) => 0;
            }
            if (!Take("(")) throw Error($"Unknown name \"{name}\". Use value or previous");
            var args = new List<Func<double, double, double>>();
            if (!Take(")"))
            {
                do args.Add(Or()); while (Take(","));
                if (!Take(")")) throw Error("Missing \")\" after the function's arguments");
            }
            Func<double, double, double> One(Func<double, double> f)
            {
                if (args.Count != 1) throw Error($"{name} takes one number");
                var a = args[0];
                return (v, p) => f(a(v, p));
            }
            Func<double, double, double> Two(Func<double, double, double> f)
            {
                if (args.Count != 2) throw Error($"{name} takes two numbers");
                var a = args[0]; var b = args[1];
                return (v, p) => f(a(v, p), b(v, p));
            }
            return name switch
            {
                "abs" => One(Math.Abs),
                "floor" => One(Math.Floor),
                "ceil" => One(Math.Ceiling),
                "round" => One(x => Math.Round(x, MidpointRounding.AwayFromZero)),
                "sqrt" => One(Math.Sqrt),
                "min" => Two(Math.Min),
                "max" => Two(Math.Max),
                _ => throw Error($"Unknown function \"{name}\". Use abs, min, max, floor, ceil, round, or sqrt")
            };
        }
    }
}
