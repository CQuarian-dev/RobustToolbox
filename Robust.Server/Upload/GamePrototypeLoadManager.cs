// SCM-start
using System;
using System.Diagnostics;
using System.Text;
using Robust.Shared.Prototypes;
// SCM-end
using Robust.Server.Console;
using Robust.Server.Player;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Upload;

namespace Robust.Server.Upload;

/// <summary>
///     Manages sending runtime-loaded prototypes from game staff to clients.
/// </summary>
public sealed partial class GamePrototypeLoadManager : SharedPrototypeLoadManager
{
    [Dependency] private IServerNetManager _netManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IConGroupController _controller = default!;
    [Dependency] private ILogManager _logManager = default!;

    private ISawmill _sawmill = default!;

    public override void Initialize()
    {
        base.Initialize();

        _sawmill = _logManager.GetSawmill("adminbus");
    }

    // SCM-start
    private long _attempt;

    public override void SendGamePrototype(string prototype)
    {
        Upload(new GamePrototypeLoadMessage { PrototypeData = prototype }, null);
    }

    protected override void LoadPrototypeData(GamePrototypeLoadMessage message)
    {
        Upload(message, message.MsgChannel);
    }

    private void Upload(GamePrototypeLoadMessage message, INetChannel? sender)
    {
        var start = Stopwatch.GetTimestamp();
        var gc = GC.GetTotalPauseDuration();
        var source = sender == null
            ? "source=server"
            : $"source=client name={PrototypeUploadDiagnostics.OneLine(sender.UserName, 96)} userId={sender.UserId}";
        var data = message.PrototypeData;
        var header = $"Prototype upload attempt={++_attempt} {source} bytes={Encoding.UTF8.GetByteCount(data)}";
        _sawmill.Info("{Header:l} started", header);

        var result = "failed";
        var diagnostics = new PrototypeUploadDiagnostics();
        try
        {
            if (sender != null && (!_playerManager.TryGetSessionByChannel(sender, out var player) ||
                                   !_controller.CanCommand(player, "loadprototype")))
            {
                result = "denied";
                sender.Disconnect("Sent prototype message without permission!");
                return;
            }

            if (!TryLoadPrototypeData(data, diagnostics, out var clientData))
            {
                result = "rejected";
                return;
            }

            // The server has already applied the change if distribution fails.
            result = "broadcast_failed";
            message.PrototypeData = clientData;
            _netManager.ServerSendToAll(message);
            result = "accepted";
        }
        catch (Exception e)
        {
            diagnostics.Failure = e;
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            var pause = GC.GetTotalPauseDuration() - gc;
            var details = $"result={result} total={elapsed.TotalMilliseconds:F2}ms gc={pause.TotalMilliseconds:F2}ms " +
                          $"count={diagnostics.Count} ids=[{diagnostics.Ids}]";
            if (result == "denied")
                details += " reason=loadprototype_permission";
            else if (diagnostics.Failure is { } failure)
                details += $" rollback={diagnostics.Rollback} reason={PrototypeUploadDiagnostics.OneLine(failure.GetBaseException().Message, 320)}";
            else
                details += $" parse={diagnostics.ParseMs:F2}ms read={diagnostics.ReadMs:F2}ms freeze={diagnostics.FreezeMs:F2}ms " +
                           $"categories={diagnostics.CategoriesMs:F2}ms events={diagnostics.EventsMs:F2}ms";

            var level = result switch
            {
                "accepted" => LogLevel.Info,
                "denied" => LogLevel.Warning,
                _ => LogLevel.Error,
            };
            _sawmill.Log(level, diagnostics.Failure, "{Header:l} {Details:l}", header, details);
        }
    }
    // SCM-end

    internal void SendToNewUser(INetChannel channel)
    {
        if (LoadedPrototypes.Count == 0)
            return;

        // Just dump all the prototypes on connect, before them missing could be an issue.
        var msg = new GamePrototypeLoadMessage
        {
            PrototypeData = CombinedUploads() // SCM
        };
        channel.SendMessage(msg);
    }
}
