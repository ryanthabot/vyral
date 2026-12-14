using System;
using Xunit;

namespace VyralBot.UI.Tests;

/// <summary>
/// Unit pins for the shared <see cref="SourcePin"/> extraction helper
/// (issue #471): braces inside string literals, char literals and
/// comments in a target method body must not truncate or overrun the
/// extracted body, the way the previous per-file naive brace counters
/// did (see the reproduction: '}' in a string/comment truncated the
/// body, '{' in a string overran into the next method).
/// </summary>
public class SourcePinTests
{
    [Fact]
    public void ExtractMethodBody_CloseBraceInStringLiteral_DoesNotTruncate()
    {
        const string source = """
            class C {
                void M()
                {
                    var s = "}";
                    DoThing();
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M()");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_OpenBraceInStringLiteral_DoesNotOverrun()
    {
        const string source = """
            class C {
                void M()
                {
                    var s = "{";
                    var t = "a \" } \" b";
                    DoThing();
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M()");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_BracesInComments_DoNotCorruptBody()
    {
        const string source = """
            class C {
                void M()
                {
                    // a stray } in a line comment
                    /* and a { and } in a block comment */
                    DoThing();
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M()");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_BracesInCharLiterals_DoNotCorruptBody()
    {
        const string source = """
            class C {
                void M()
                {
                    var a = '}';
                    var b = '{';
                    var c = '\'';
                    var d = '"';
                    DoThing();
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M()");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_VerbatimAndInterpolatedStrings_DoNotCorruptBody()
    {
        const string source = """
            class C {
                void M(string name)
                {
                    var v = @" } { "" still a string } ";
                    var s = $"hi {name} }} literal {{ brace";
                    var t = $"{"}"}";
                    DoThing();
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M(string name)");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_RawStrings_DoNotCorruptBody()
    {
        // Built with concatenation: the snippet itself contains raw-string
        // delimiters that would terminate a raw literal in this file.
        var source =
            "class C {\n" +
            "    void M(string name)\n" +
            "    {\n" +
            "        var r = \"\"\" } { \"\"\";\n" +
            "        var ir = $\"\"\"{name} } {{ \"\"\";\n" +
            "        DoThing();\n" +
            "    }\n" +
            "    void Next() { DoOther(); }\n" +
            "}\n";

        var body = SourcePin.ExtractMethodBody(source, "void M(string name)");

        Assert.Contains("DoThing()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_NestedBraces_StillBalance()
    {
        const string source = """
            class C {
                void M(bool x)
                {
                    if (x) { DoThing(); }
                    Action a = () => { DoMore(); };
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractMethodBody(source, "void M(bool x)");

        Assert.Contains("DoThing()", body);
        Assert.Contains("DoMore()", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractMethodBody_LongBodyPast900Chars_ExtractedFully()
    {
        // The Issue276 motivation: a fixed 900-char slice silently misses
        // a pinned call that lands past char 900 of the method.
        var source =
            "void ClearBroadcastLike() { var pad = \"" + new string('x', 2000) +
            "\"; Interlocked.CompareExchange(ref BroadcastAsync, null, expectedBroadcast); }" +
            " void Next() { DoOther(); }";

        var body = SourcePin.ExtractMethodBody(source, "void ClearBroadcastLike()");

        Assert.Contains(
            "Interlocked.CompareExchange(ref BroadcastAsync, null, expectedBroadcast)", body);
        Assert.DoesNotContain("DoOther()", body);
    }

    [Fact]
    public void ExtractSection_BoundedByDelimiters_NotFixedLength()
    {
        const string source =
            "before <section>start-marker CONTENT <end/> after-marker trailing";

        var section = SourcePin.ExtractSection(source, "start-marker", "<end/>");

        Assert.StartsWith("start-marker", section, StringComparison.Ordinal);
        Assert.Contains("CONTENT", section);
        Assert.EndsWith("<end/>", section, StringComparison.Ordinal);
        Assert.DoesNotContain("before", section);
        Assert.DoesNotContain("trailing", section);
    }

    [Fact]
    public void ExtractCatchBlock_BraceInStringInsideCatch_ExtractedFully()
    {
        const string source = """
            class C {
                void M()
                {
                    try { Work(); }
                    catch (Exception ex)
                    {
                        var s = "}";
                        Handle(ex);
                    }
                }
                void Next() { DoOther(); }
            }
            """;

        var body = SourcePin.ExtractCatchBlock(source, "Handle(ex)");

        Assert.Contains("Handle(ex)", body);
        Assert.DoesNotContain("DoOther()", body);
        Assert.DoesNotContain("Work()", body);
    }
}
