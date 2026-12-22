using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.Toolshed.Syntax;
using Robust.Shared.Toolshed.TypeParsers;
using Robust.Shared.Toolshed.TypeParsers.Math;

namespace Robust.UnitTesting.Shared.Toolshed;

// Find a silly little bug or a goof?
// Add a test here to make sure it doesn't come back.
internal sealed partial class ToolshedParserTest
{
    // LuaM-start
    [Test]
    public async Task CommandDepthIsBoundedAndRestored()
    {
        await Server.WaitAssertion(() =>
        {
            const int nearLimit = ParsedCommand.MaxCommandDepth - 1;
            var parser = new ParserContext("i 1 + { i 2 }", Toolshed) { CommandDepth = nearLimit };
            Assert.That(CommandRun.TryParse(parser, null, null, out _), Is.False);
            Assert.That(parser.Error, Is.TypeOf<ParsedCommand.CommandNestingError>());
            Assert.That(parser.CommandDepth, Is.EqualTo(nearLimit));

            var completion = new ParserContext("i 1 + { i 2 }", Toolshed)
            {
                GenerateCompletions = true,
                CommandDepth = nearLimit
            };
            Assert.That(CommandRun.TryParse(completion, null, null, out _), Is.False);
            Assert.That(completion.Completions, Is.Null);
            Assert.That(completion.CommandDepth, Is.EqualTo(nearLimit));

            var flat = new ParserContext("i 1 + 2", Toolshed) { CommandDepth = nearLimit };
            Assert.That(CommandRun.TryParse(flat, null, null, out _), Is.True);
            Assert.That(flat.CommandDepth, Is.EqualTo(nearLimit));
            AssertResult("i 1 + { i 2 }", 3);
        });
    }
    // LuaM-end

    // Memorializing the fact I never fixed this shit in BQL reee
    [Test, TestOf(typeof(Quantity))]
    public async Task Bug_QuantityPercentage_BeforeTime()
    {
        await Server.WaitAssertion(() => AssertResult("val Quantity 50%", new Quantity(null, 0.5f)));
    }

    // Toolshed outputting the wrong error kind here, it should not be an unknown command error.
    [Test, TestOf(typeof(ValueRef<>))]
    public async Task Bug_ValueRefUnknownCommandError_08_22_2023()
    {
        await Server.WaitAssertion(() =>
        {
            ParseError<InvalidColor>("val Color 180deg");
        });
    }
}
