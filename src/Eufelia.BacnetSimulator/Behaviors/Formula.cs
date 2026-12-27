using System.Globalization;

namespace Eufelia.FieldNode.Behaviors;

// Parse once. Nodes close over other nodes or a resolved sample, never source text at scan time.
internal sealed class Formula(string source, BehaviorContext context, Action? chargeNode)
{
    private int _pos;
    private int _nodes;

    public Func<double> Compile()
    {
        if (source.Length > 2048) throw Error("maximum length is 2048");
        var value = Parse(0);
        Skip();
        if (_pos != source.Length) throw Error("unexpected token");
        return value;
    }

    private ArgumentException Error(string message) => new($"formula at column {_pos + 1}: {message}");
    private void Skip() { while (_pos < source.Length && char.IsWhiteSpace(source[_pos])) _pos++; }
    private bool Take(string token)
    {
        Skip();
        if (!source.AsSpan(_pos).StartsWith(token, StringComparison.Ordinal)) return false;
        _pos += token.Length;
        return true;
    }
    private void Expect(string token) { if (!Take(token)) throw Error($"expected '{token}'"); }

    private static readonly (string Op, int Power)[] Operators =
    [
        ("<=", 1), (">=", 1), ("==", 1), ("!=", 1), ("<", 1), (">", 1),
        ("+", 2), ("-", 2), ("*", 3), ("/", 3), ("%", 3), ("^", 4)
    ];

    private Func<double> Parse(int min)
    {
        if (++_nodes > 128) throw Error("maximum complexity is 128 nodes");
        chargeNode?.Invoke();
        var left = Atom();
        while (true)
        {
            var (op, power) = Array.Find(Operators, o => o.Power >= min && Take(o.Op));
            if (op == null) return left;
            var a = left;
            var b = Parse(op == "^" ? power : power + 1);
            left = op switch
            {
                "+" => () => a() + b(), "-" => () => a() - b(), "*" => () => a() * b(),
                "/" => () => a() / b(), "%" => () => a() % b(), "^" => () => Math.Pow(a(), b()),
                "<" => () => a() < b() ? 1 : 0, ">" => () => a() > b() ? 1 : 0,
                "<=" => () => a() <= b() ? 1 : 0, ">=" => () => a() >= b() ? 1 : 0,
                "==" => () => a() == b() ? 1 : 0, _ => () => a() != b() ? 1 : 0
            };
        }
    }

    private Func<double> Atom()
    {
        if (Take("(")) { var value = Parse(0); Expect(")"); return value; }
        if (Take("-")) { var operand = Parse(4); return () => -operand(); }
        if (Take("+")) return Parse(4);
        if (_pos >= source.Length) throw Error("expected value");
        int start = _pos;
        if (char.IsAsciiDigit(source[_pos]) || source[_pos] == '.')
        {
            while (_pos < source.Length && (char.IsAsciiDigit(source[_pos]) || source[_pos] == '.')) _pos++;
            if (_pos < source.Length && source[_pos] is 'e' or 'E')
            {
                _pos++;
                if (_pos < source.Length && source[_pos] is '+' or '-') _pos++;
                while (_pos < source.Length && char.IsAsciiDigit(source[_pos])) _pos++;
            }
            if (!double.TryParse(source.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var number) || !double.IsFinite(number)) throw Error("invalid number");
            return () => number;
        }

        while (_pos < source.Length && char.IsAsciiLetterOrDigit(source[_pos])) _pos++;
        var name = source[start.._pos];
        if (!Take("(")) return name switch
        {
            "t" => () => context.T, "dt" => () => context.Dt,
            "hour" => () => context.Now.Hour, "minute" => () => context.Now.Minute,
            "dayOfWeek" => () => (int)context.Now.DayOfWeek, "occupied" => () => context.Occupied ? 1 : 0,
            _ => throw Error($"unknown variable '{name}'")
        };
        if (name is "ref" or "local")
        {
            Expect("\"");
            var end = source.IndexOf('"', _pos);
            if (end < 0) throw Error("missing closing quote");
            var key = source[_pos..end];
            _pos = end + 1;
            Expect(")");
            return context.Read(key, name == "local");
        }

        var a = Parse(0);
        if (Take(")")) return name switch
        {
            "abs" => () => Math.Abs(a()), "sin" => () => Math.Sin(a()), "cos" => () => Math.Cos(a()),
            _ => throw Error($"unknown unary function '{name}'")
        };
        Expect(",");
        var b = Parse(0);
        if (Take(")")) return name switch
        {
            "min" => () => Math.Min(a(), b()), "max" => () => Math.Max(a(), b()),
            "step" => () => b() >= a() ? 1 : 0,
            _ => throw Error($"unknown two-argument function '{name}'")
        };
        Expect(",");
        var c = Parse(0);
        Expect(")");
        return name switch
        {
            "clamp" => () => Math.Min(Math.Max(a(), b()), c()),
            "if" => () => a() != 0 ? b() : c(),
            "lerp" => () => double.Lerp(a(), b(), c()),
            _ => throw Error($"unknown three-argument function '{name}'")
        };
    }
}
