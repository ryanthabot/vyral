using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Issue #228 (scout round-11 deferral): no test may use the fixed
/// ~300ms <c>Task.Delay(300)</c> wait that flakes under parallel load.
/// Waits must be signal/deadline polls (TCS signals, gated handlers, or
/// bounded condition polls) as in the #212/#199 deflakes. The 300ms
/// sites present when this guard landed were converted case by case:
/// positive conditions became bounded polls; negative assertions became
/// sentinel-based (FIFO/positive-control ordering) or synchronous
/// (handlers whose decision is made before the invoke returns).
///
/// Issue #317 item 1: the original single-regex pin
/// (<c>Task\.Delay\(\s*(300|TimeSpan\.FromMilliseconds\(\s*300\s*\))\s*\)</c>)
/// missed token variants that a creeping fixed wait could hide behind:
/// a second (token) argument, named arguments, casts, redundant parens,
/// C# digit separators (<c>3_00</c>), hex (<c>0x12C</c>), numeric
/// suffixes (<c>300u</c>), whitespace around the dot, qualified /
/// <c>global::</c> names, <c>TimeSpan.FromMilliseconds</c> with a token,
/// <c>TimeSpan.FromSeconds(0.3)</c> / <c>FromTicks(3_000_000)</c>, and
/// constant-folded integer arithmetic (<c>30 * 10</c>, <c>100 + 200</c>,
/// <c>600 / 2</c>) or a <c>const</c>/<c>static readonly</c> field that
/// folds to 300. The detector below therefore parses the first
/// Task.Delay argument and constant-evaluates it instead of matching one
/// literal spelling. String/char literals and comments are masked out
/// first, so doc pins that merely quote the banned spelling do not
/// false-positive. Known limits: line-based (a call split across lines
/// before the value is not seen) and name-based constants defined in
/// another file are not resolved — broaden the pins here when such a
/// form appears in the tree.
/// </summary>
public class FixedDelay300GuardTests
{
    private static readonly Regex DelayCall = new(
        @"(?<![A-Za-z0-9_])Task\s*\.\s*Delay\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex ConstDecl = new(
        @"\b(?:const|static\s+readonly|readonly)\s+(?:int|long|uint|ulong|short|ushort|byte|sbyte)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*([^;]+);",
        RegexOptions.Compiled);

    private static readonly Regex NamedArgPrefix = new(
        @"^[A-Za-z_][A-Za-z0-9_]*\s*:\s*",
        RegexOptions.Compiled);

    private static readonly Regex TimeSpanFactoryCall = new(
        @"From(Milliseconds|Seconds|Ticks)\s*\(",
        RegexOptions.Compiled);

    private static readonly HashSet<string> CastTypes = new(StringComparer.Ordinal)
    {
        "int", "long", "uint", "ulong", "short", "ushort", "byte", "sbyte",
        "double", "float", "decimal", "System.Int32", "System.Int64",
    };

    [Fact]
    public void NoTestUsesFixedTaskDelay300()
    {
        var root = FindRepoRoot();
        Assert.True(root is not null, "could not locate repo root (VyralBot/src) from " + AppContext.BaseDirectory);

        var testsDir = Path.Combine(root!, "tests", "VyralBot.UI.Tests");
        Assert.True(Directory.Exists(testsDir), $"test source dir not found: {testsDir}");

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            // This guard names the banned pattern in its own fixtures. The
            // detector masks string literals, but keep the self-skip so a
            // raw-string fixture can never self-trip the scan.
            if (string.Equals(Path.GetFileName(file), nameof(FixedDelay300GuardTests) + ".cs", StringComparison.Ordinal))
                continue;

            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
                continue;

            var lines = File.ReadAllLines(file);
            foreach (var index in FindFixedDelay300Lines(lines))
                violations.Add($"{Path.GetRelativePath(root!, file)}:{index + 1}: {lines[index].Trim()}");
        }

        Assert.True(violations.Count == 0,
            "fixed 300ms Task.Delay wait(s) in tests (issue #228/#317) — replace with a signal/deadline poll:\n"
            + string.Join("\n", violations));
    }

    // ------------------------------------------------------------------
    // #317 item 1: negative fixtures — token variants the old regex
    // missed (each must be DETECTED as a fixed 300ms wait).
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("await Task.Delay(300);")]
    [InlineData("await Task.Delay( 300 );")]
    [InlineData("await Task.Delay(300, ct);")]
    [InlineData("await Task.Delay(millisecondsDelay: 300);")]
    [InlineData("await Task.Delay((int)300);")]
    [InlineData("await Task.Delay((300));")]
    [InlineData("await Task.Delay(3_00);")]
    [InlineData("await Task.Delay(0x12C);")]
    [InlineData("await Task.Delay(30 * 10);")]
    [InlineData("await Task.Delay(100 + 200);")]
    [InlineData("await Task.Delay(600 / 2);")]
    [InlineData("await Task.Delay(300u);")]
    [InlineData("await System.Threading.Tasks.Task.Delay(300);")]
    [InlineData("await global::System.Threading.Tasks.Task.Delay(300);")]
    [InlineData("await Task . Delay ( 300 );")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(300));")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(300), ct);")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(30 * 10));")]
    [InlineData("await Task.Delay(TimeSpan.FromSeconds(0.3));")]
    [InlineData("await Task.Delay(TimeSpan.FromSeconds(.3));")]
    [InlineData("await Task.Delay(TimeSpan.FromTicks(3_000_000));")]
    [InlineData("return Task.Delay(TimeSpan.FromMilliseconds((int)300));")]
    [InlineData("const int ThirtyTimesTen = 30 * 10;\nawait Task.Delay(ThirtyTimesTen);")]
    [InlineData("private const int FixedWait = 300;\nawait Task.Delay(FixedWait, ct);")]
    public void Guard_DetectsFixed300TokenVariants(string code)
    {
        Assert.True(IsFixedDelay300(code), $"detector missed fixed-300 form: {code}");
    }

    // ------------------------------------------------------------------
    // #317 item 1: benign fixtures — waits that are NOT the banned
    // fixed 300ms (poll slices, longer backstops, variables, quoted
    // spellings, comments) must NOT be flagged.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("await Task.Delay(10);")]
    [InlineData("await Task.Delay(10, ct);")]
    [InlineData("await Task.Delay(3000);")]
    [InlineData("await Task.Delay(3_000);")]
    [InlineData("await Task.Delay(301);")]
    [InlineData("await Task.Delay(30 * 11);")]
    [InlineData("await Task.Delay(timeoutMs);")]
    [InlineData("await Task.Delay(_delayMs, ct);")]
    [InlineData("await Task.Delay((MessageCount - seq) * 20);")]
    [InlineData("await Task.Delay(TimeSpan.FromSeconds(5));")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(3000));")]
    [InlineData("await Task.Delay(TimeSpan.FromMilliseconds(250));")]
    [InlineData("await Task.Delay(Timeout.InfiniteTimeSpan, ct);")]
    [InlineData("const int PollSlice = 10;\nawait Task.Delay(PollSlice);")]
    [InlineData("var s = \"Task.Delay(300)\";")]
    [InlineData("// await Task.Delay(300); was the old flaky wait")]
    [InlineData("/* await Task.Delay(300); */ await Task.Delay(10);")]
    public void Guard_IgnoresNon300AndQuotedForms(string code)
    {
        Assert.False(IsFixedDelay300(code), $"detector false-positive on benign form: {code}");
    }

    // ------------------------------------------------------------------
    // Detector (internal so the fixtures above pin the exact logic the
    // tree scan uses — no second regex copy to drift).
    // ------------------------------------------------------------------

    internal static bool IsFixedDelay300(string source)
        => FindFixedDelay300Lines(source.Split('\n')).Count > 0;

    internal static List<int> FindFixedDelay300Lines(IReadOnlyList<string> lines)
    {
        var violations = new List<int>();
        var constValues = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            var masked = MaskNonCode(lines[i]);

            foreach (Match decl in ConstDecl.Matches(masked))
            {
                if (TryEvaluateIntegerConstant(decl.Groups[2].Value, constValues, out var value, out var integral)
                    && integral)
                {
                    constValues[decl.Groups[1].Value] = (long)value;
                }
            }

            if (LineHasFixedDelay300(masked, constValues))
                violations.Add(i);
        }

        return violations;
    }

    private static bool LineHasFixedDelay300(string maskedLine, IReadOnlyDictionary<string, long> constValues)
    {
        foreach (Match call in DelayCall.Matches(maskedLine))
        {
            var arg = ExtractFirstArgument(maskedLine, call.Index + call.Length);
            if (arg is null)
                continue;

            if (IsTimeSpan300(arg, constValues))
                return true;

            if (TryEvaluateIntegerConstant(StripNamedArg(arg), constValues, out var value, out _)
                && value == 300)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the first argument starting just after a call's '('.
    /// Stops at a top-level comma or the call's closing paren; nested
    /// parens (casts, TimeSpan factories, folded expressions) balance.
    /// </summary>
    private static string? ExtractFirstArgument(string line, int start)
    {
        var depth = 1;
        for (var i = start; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '(')
                depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                    return line[start..i];
            }
            else if (c == ',' && depth == 1)
            {
                return line[start..i];
            }
        }

        // Unterminated on this line (multi-line call): evaluate what is
        // present so `Task.Delay(300,` still trips the guard.
        return start < line.Length ? line[start..] : null;
    }

    private static bool IsTimeSpan300(string arg, IReadOnlyDictionary<string, long> constValues)
    {
        var factory = TimeSpanFactoryCall.Match(arg);
        if (!factory.Success)
            return false;

        var innerStart = factory.Index + factory.Length;
        var depth = 1;
        var innerEnd = arg.Length;
        for (var i = innerStart; i < arg.Length; i++)
        {
            if (arg[i] == '(')
                depth++;
            else if (arg[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    innerEnd = i;
                    break;
                }
            }
        }

        var inner = arg[innerStart..innerEnd];
        return factory.Groups[1].Value switch
        {
            "Milliseconds" => TryEvaluateIntegerConstant(StripNamedArg(inner), constValues, out var ms, out _)
                && ms == 300,
            "Ticks" => TryEvaluateIntegerConstant(StripNamedArg(inner), constValues, out var ticks, out _)
                && ticks == 3_000_000,
            "Seconds" => TryParseSecondsConstant(inner, out var seconds)
                && Math.Abs(seconds - 0.3) < 1e-9,
            _ => false,
        };
    }

    private static bool TryParseSecondsConstant(string text, out double value)
    {
        value = 0;
        var t = text.Trim();
        // Strip a leading (double)/(float)/(decimal) cast or outer parens.
        while (t.StartsWith("(", StringComparison.Ordinal))
        {
            var close = t.IndexOf(')');
            if (close < 0)
                return false;
            var inside = t[1..close].Trim();
            if (CastTypes.Contains(inside))
            {
                t = t[(close + 1)..].Trim();
                continue;
            }

            if (t.EndsWith(")", StringComparison.Ordinal) && BalancedOuterParens(t))
            {
                t = t[1..^1].Trim();
                continue;
            }

            break;
        }

        return double.TryParse(t.Replace("_", string.Empty), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value);
    }

    private static bool BalancedOuterParens(string t)
    {
        var depth = 0;
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] == '(')
                depth++;
            else if (t[i] == ')')
            {
                depth--;
                if (depth == 0 && i != t.Length - 1)
                    return false;
            }
        }

        return depth == 0;
    }

    private static string StripNamedArg(string arg)
    {
        var trimmed = arg.Trim();
        if (trimmed.Contains("::", StringComparison.Ordinal))
            return trimmed;
        var match = NamedArgPrefix.Match(trimmed);
        return match.Success ? trimmed[match.Length..] : trimmed;
    }

    // ------------------------------------------------------------------
    // Constant-expression evaluation: literals (dec/hex, '_' separators,
    // u/l suffixes), casts, parens, unary +/-, + - * / % and const names
    // already collected. Anything else (variables, calls, member access)
    // is not a folded constant and evaluates to false.
    // ------------------------------------------------------------------

    private enum TokenKind { Number, Plus, Minus, Star, Slash, Percent, LParen, RParen, Cast }

    private readonly struct Token
    {
        public TokenKind Kind { get; }
        public double Value { get; }
        public bool Integral { get; }

        public Token(TokenKind kind, double value = 0, bool integral = true)
        {
            Kind = kind;
            Value = value;
            Integral = integral;
        }
    }

    private static bool TryEvaluateIntegerConstant(
        string text,
        IReadOnlyDictionary<string, long> constValues,
        out double value,
        out bool integral)
    {
        value = 0;
        integral = true;
        if (!TryTokenize(text, constValues, out var tokens) || tokens.Count == 0)
            return false;

        var parser = new ConstantParser(tokens);
        return parser.TryParseAll(out value, out integral);
    }

    private static bool TryTokenize(
        string text,
        IReadOnlyDictionary<string, long> constValues,
        out List<Token> tokens)
    {
        tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '(')
            {
                var probe = i + 1;
                while (probe < text.Length && char.IsWhiteSpace(text[probe]))
                    probe++;
                var idStart = probe;
                while (probe < text.Length && (char.IsLetterOrDigit(text[probe]) || text[probe] == '_' || text[probe] == '.'))
                    probe++;
                var id = text[idStart..probe];
                var afterId = probe;
                while (afterId < text.Length && char.IsWhiteSpace(text[afterId]))
                    afterId++;
                if (afterId < text.Length && text[afterId] == ')' && CastTypes.Contains(id))
                {
                    tokens.Add(new Token(TokenKind.Cast));
                    i = afterId + 1;
                }
                else
                {
                    tokens.Add(new Token(TokenKind.LParen));
                    i++;
                }

                continue;
            }

            if (char.IsDigit(c) || (c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                if (!TryReadNumber(text, ref i, out var number))
                    return false;
                tokens.Add(number);
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;
                var name = text[start..i];
                if (!constValues.TryGetValue(name, out var constValue))
                    return false;
                tokens.Add(new Token(TokenKind.Number, constValue, integral: true));
                continue;
            }

            var kind = c switch
            {
                '+' => TokenKind.Plus,
                '-' => TokenKind.Minus,
                '*' => TokenKind.Star,
                '/' => TokenKind.Slash,
                '%' => TokenKind.Percent,
                ')' => TokenKind.RParen,
                _ => (TokenKind)(-1),
            };
            if (kind == (TokenKind)(-1))
                return false;
            tokens.Add(new Token(kind));
            i++;
        }

        return true;
    }

    private static bool TryReadNumber(string text, ref int i, out Token token)
    {
        token = default;
        var start = i;
        var isHex = i + 1 < text.Length
            && text[i] == '0'
            && (text[i + 1] == 'x' || text[i + 1] == 'X');
        if (isHex)
        {
            i += 2;
            var hexStart = i;
            while (i < text.Length && (Uri.IsHexDigit(text[i]) || text[i] == '_'))
                i++;
            if (i == hexStart)
                return false;
            var digits = text[hexStart..i].Replace("_", string.Empty);
            while (i < text.Length && (text[i] == 'u' || text[i] == 'U' || text[i] == 'l' || text[i] == 'L'))
                i++;
            if (!long.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexValue))
                return false;
            token = new Token(TokenKind.Number, hexValue, integral: true);
            return true;
        }

        var integral = true;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '_'))
            i++;
        if (i < text.Length && text[i] == '.')
        {
            integral = false;
            i++;
            while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '_'))
                i++;
        }

        if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
        {
            var expEnd = i + 1;
            if (expEnd < text.Length && (text[expEnd] == '+' || text[expEnd] == '-'))
                expEnd++;
            if (expEnd < text.Length && char.IsDigit(text[expEnd]))
            {
                integral = false;
                i = expEnd;
                while (i < text.Length && char.IsDigit(text[i]))
                    i++;
            }
        }

        while (i < text.Length && (text[i] == 'u' || text[i] == 'U' || text[i] == 'l' || text[i] == 'L'))
            i++;

        var literal = text[start..i];
        // Strip separators/suffixes for parsing (suffix already consumed
        // by the scan above, so trim trailing u/l left in the slice).
        var cleaned = literal.TrimEnd('u', 'U', 'l', 'L').Replace("_", string.Empty);
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return false;
        token = new Token(TokenKind.Number, value, integral);
        return true;
    }

    private sealed class ConstantParser
    {
        private readonly List<Token> _tokens;
        private int _pos;
        private bool _failed;

        public ConstantParser(List<Token> tokens) => _tokens = tokens;

        public bool TryParseAll(out double value, out bool integral)
        {
            value = ParseExpr(out integral);
            return !_failed && _pos == _tokens.Count;
        }

        private double ParseExpr(out bool integral)
        {
            var left = ParseTerm(out integral);
            while (!_failed && Peek(out var op) && (op.Kind == TokenKind.Plus || op.Kind == TokenKind.Minus))
            {
                _pos++;
                var right = ParseTerm(out var rightIntegral);
                integral &= rightIntegral;
                left = op.Kind == TokenKind.Plus ? left + right : left - right;
            }

            return left;
        }

        private double ParseTerm(out bool integral)
        {
            var left = ParseFactor(out integral);
            while (!_failed && Peek(out var op)
                && (op.Kind == TokenKind.Star || op.Kind == TokenKind.Slash || op.Kind == TokenKind.Percent))
            {
                _pos++;
                var right = ParseFactor(out var rightIntegral);
                integral &= rightIntegral;
                if (op.Kind == TokenKind.Star)
                {
                    left *= right;
                }
                else
                {
                    if (right == 0)
                    {
                        _failed = true;
                        return 0;
                    }

                    // C# constant folding uses integer division/remainder
                    // for integral operands; mirror it so 601/2 folds to 300.
                    if (op.Kind == TokenKind.Slash)
                    {
                        left = integral && rightIntegral
                            ? (double)((long)left / (long)right)
                            : left / right;
                    }
                    else
                    {
                        left = integral && rightIntegral
                            ? (double)((long)left % (long)right)
                            : left % right;
                    }
                }
            }

            return left;
        }

        private double ParseFactor(out bool integral)
        {
            integral = true;
            if (!Peek(out var token))
            {
                _failed = true;
                return 0;
            }

            switch (token.Kind)
            {
                case TokenKind.Cast:
                    _pos++;
                    return ParseFactor(out integral);
                case TokenKind.Plus:
                    _pos++;
                    return ParseFactor(out integral);
                case TokenKind.Minus:
                    _pos++;
                    var negated = ParseFactor(out integral);
                    return -negated;
                case TokenKind.LParen:
                    _pos++;
                    var inner = ParseExpr(out integral);
                    if (!Peek(out var close) || close.Kind != TokenKind.RParen)
                    {
                        _failed = true;
                        return 0;
                    }

                    _pos++;
                    return inner;
                case TokenKind.Number:
                    _pos++;
                    integral = token.Integral;
                    return token.Value;
                default:
                    _failed = true;
                    return 0;
            }
        }

        private bool Peek(out Token token)
        {
            if (_pos < _tokens.Count)
            {
                token = _tokens[_pos];
                return true;
            }

            token = default;
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Masking: blank out string/char literals and comments so quoted
    // spellings of the banned pattern never trip the scan.
    // ------------------------------------------------------------------

    private static string MaskNonCode(string line)
    {
        var chars = line.ToCharArray();
        var i = 0;
        void Blank(int from, int toExclusive)
        {
            for (var k = from; k < toExclusive && k < chars.Length; k++)
                chars[k] = ' ';
        }

        while (i < line.Length)
        {
            var c = line[i];
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                Blank(i, line.Length);
                break;
            }

            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                var end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var stop = end < 0 ? line.Length : end + 2;
                Blank(i, stop);
                i = stop;
                continue;
            }

            var verbatimQuote = VerbatimQuoteIndex(line, i);
            if (verbatimQuote >= 0)
            {
                var stop = SkipVerbatimString(line, verbatimQuote);
                Blank(i, stop);
                i = stop;
                continue;
            }

            if (c == '"' || (c == '$' && i + 1 < line.Length && line[i + 1] == '"'))
            {
                var quote = c == '$' ? i + 1 : i;
                var stop = SkipRegularString(line, quote);
                Blank(i, stop);
                i = stop;
                continue;
            }

            if (c == '\'')
            {
                var stop = SkipCharLiteral(line, i);
                Blank(i, stop);
                i = stop;
                continue;
            }

            i++;
        }

        return new string(chars);
    }

    private static int VerbatimQuoteIndex(string line, int i)
    {
        if (i + 1 < line.Length && line[i] == '@' && line[i + 1] == '"')
            return i + 1;
        if (i + 2 < line.Length && line[i] == '$' && line[i + 1] == '@' && line[i + 2] == '"')
            return i + 2;
        if (i + 2 < line.Length && line[i] == '@' && line[i + 1] == '$' && line[i + 2] == '"')
            return i + 2;
        return -1;
    }

    private static int SkipVerbatimString(string line, int quote)
    {
        var i = quote + 1;
        while (i < line.Length)
        {
            if (line[i] == '"')
            {
                if (i + 1 < line.Length && line[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return line.Length;
    }

    private static int SkipRegularString(string line, int quote)
    {
        var i = quote + 1;
        while (i < line.Length)
        {
            if (line[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (line[i] == '"')
                return i + 1;
            i++;
        }

        return line.Length;
    }

    private static int SkipCharLiteral(string line, int quote)
    {
        var i = quote + 1;
        while (i < line.Length)
        {
            if (line[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (line[i] == '\'')
                return i + 1;
            i++;
        }

        return line.Length;
    }

    private static string? FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "VyralBot/src/VyralBot.Integrations/Discord/DiscordService.cs");
                if (File.Exists(candidate))
                    return dir.FullName;

                dir = dir.Parent;
            }
        }

        return null;
    }
}
