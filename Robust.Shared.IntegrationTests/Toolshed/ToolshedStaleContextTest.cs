using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.Player;
using Robust.Shared.Console;
using Robust.Shared.Enums;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Toolshed;
using Robust.Shared.Toolshed.Errors;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.Toolshed;

// LuaM
/// <summary>
///     A player's toolshed context outlives the connection. After a disconnect its shell is null, and a null session
///     reads as the server console, so a command sent on reconnect, before the session is InGame again, ran with full
///     permissions. Fixed by the backport of space-wizards/RobustToolbox#7257.
/// </summary>
[TestFixture]
internal sealed class ToolshedStaleContextTest : RobustIntegrationTest
{
    private record struct DeniedError(CommandSpec Command) : IConError
    {
        public FormattedMessage DescribeInner()
        {
            return FormattedMessage.FromUnformatted($"Denied {Command.FullName()}");
        }

        public string? Expression { get; set; }
        public Vector2i? IssueSpan { get; set; }
        public StackTrace? Trace { get; set; }
    }

    private sealed class DenyPlayersController : IPermissionController
    {
        public bool SawServerConsole;

        public bool CheckInvokable(CommandSpec command, ICommonSession? user, out IConError? error)
        {
            error = null;
            if (user == null)
            {
                SawServerConsole = true;
                return true;
            }

            error = new DeniedError(command);
            return false;
        }
    }

    /// <summary>
    ///     A player-owned context whose session is gone.
    /// </summary>
    private sealed class DetachedContext(ToolshedManager toolshed, NetUserId user) : IInvocationContext
    {
        private readonly List<IConError> _errors = new();
        private readonly Dictionary<string, object?> _vars = new();

        public ToolshedEnvironment Environment => Toolshed.DefaultEnvironment;
        public ICommonSession? Session => null;
        public NetUserId? User => user;
        public ToolshedManager Toolshed => toolshed;
        public bool HasErrors => _errors.Count > 0;

        public void WriteLine(string line) { }
        public void ReportError(IConError err) => _errors.Add(err);
        public IEnumerable<IConError> GetErrors() => _errors;
        public void ClearErrors() => _errors.Clear();
        public object? ReadVar(string name) => _vars.GetValueOrDefault(name);
        public void WriteVar(string name, object? value) => _vars[name] = value;
        public IEnumerable<string> GetVars() => _vars.Keys;
    }

    [Test]
    public async Task DetachedContextIsRefused()
    {
        var server = StartServer();
        await server.WaitIdleAsync();

        var toolshed = server.ResolveDependency<ToolshedManager>();
        var previous = toolshed.ActivePermissionController;

        try
        {
            await server.WaitAssertion(() =>
            {
                var controller = new DenyPlayersController();
                toolshed.ActivePermissionController = controller;
                var ctx = new DetachedContext(toolshed, new NetUserId(Guid.NewGuid()));

                Assert.That(toolshed.InvokeCommand(ctx, "i 1", null, out _), Is.False);
                Assert.That(ctx.GetErrors().OfType<DetachedSessionError>(), Is.Not.Empty);
                Assert.That(toolshed.GetCompletions(ctx, "i"), Is.Null);
                Assert.That(controller.SawServerConsole, Is.False);
            });
        }
        finally
        {
            await server.WaitPost(() => toolshed.ActivePermissionController = previous);
        }
    }

    [Test]
    public async Task StaleContextIsNotServerConsole()
    {
        var server = StartServer();
        var client = StartClient();
        await Task.WhenAll(client.WaitIdleAsync(), server.WaitIdleAsync());

        var netMan = client.ResolveDependency<IClientNetManager>();
        client.SetConnectTarget(server);
        client.Post(() => netMan.ClientConnect(null!, 0, null!));

        for (var i = 0; i < 10; i++)
        {
            await server.WaitRunTicks(1);
            await client.WaitRunTicks(1);
        }

        var toolshed = server.ResolveDependency<ToolshedManager>();
        var players = server.ResolveDependency<IPlayerManager>();
        var previous = toolshed.ActivePermissionController;
        ICommonSession session = default!;
        IConsoleShell shell = default!;

        try
        {
            // Any command creates the context; the default controller allows it.
            await server.WaitPost(() =>
            {
                session = players.Sessions.Single();
                shell = new ConsoleShell(server.ConsoleHost, session, false);
                toolshed.ActivePermissionController = null;
                toolshed.InvokeCommand(shell, "i 1", null, out _, out _);
            });

            await client.WaitPost(() => netMan.ClientDisconnect(""));
            for (var i = 0; i < 10; i++)
            {
                await server.WaitRunTicks(1);
                await client.WaitRunTicks(1);
            }

            await server.WaitAssertion(() =>
            {
                Assert.That(session.Status, Is.EqualTo(SessionStatus.Disconnected));

                var controller = new DenyPlayersController();
                toolshed.ActivePermissionController = controller;

                toolshed.InvokeCommand(shell, "i 1", null, out _, out var ctx);

                Assert.That(controller.SawServerConsole, Is.False);
                Assert.That(ctx.Session, Is.SameAs(session));
                Assert.That(ctx.GetErrors().OfType<DeniedError>(), Is.Not.Empty);
            });
        }
        finally
        {
            await server.WaitPost(() => toolshed.ActivePermissionController = previous);
        }
    }
}
