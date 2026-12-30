using System;
using System.Collections.Generic;
// SCM-start
using System.Diagnostics;
using System.IO;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
// SCM-end
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Replays;
using Robust.Shared.Serialization.Markdown.Mapping;

namespace Robust.Shared.Upload;

/// <summary>
///     Manages sending runtime-loaded prototypes from game staff to clients.
/// </summary>
public abstract partial class SharedPrototypeLoadManager : IGamePrototypeLoadManager
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IReplayRecordingManager _replay = default!;
    [Dependency] private IPrototypeManagerInternal _prototypeManager = default!;
    [Dependency] protected INetManager NetManager = default!;

    [Access(typeof(SharedPrototypeLoadManager))]
    public readonly List<string> LoadedPrototypes = new();

    private ISawmill _sawmill = default!;

    public virtual void Initialize()
    {
        _replay.RecordingStarted += OnStartReplayRecording;
        _sawmill = Logger.GetSawmill("adminbus");
        NetManager.RegisterNetMessage<GamePrototypeLoadMessage>(LoadPrototypeData);
    }

    public abstract void SendGamePrototype(string prototype);

    protected virtual void LoadPrototypeData(GamePrototypeLoadMessage message)
    {
        TryLoadPrototypeData(message.PrototypeData);
    }

    // SCM-start
    private string? _combinedUploads;

    protected bool TryLoadPrototypeData(string data) => TryLoadPrototypeData(data, null, out _);

    internal bool TryLoadPrototypeData(string data, PrototypeUploadDiagnostics? diagnostics, out string clientData)
    {
        clientData = data;
        try
        {
            // YAML changes invalidate entity localization via PrototypesReloaded.
            // Only an actual Fluent resource update needs to parse the locale files.
            if (!_prototypeManager.TryLoadUpload(data, _cfg.GetCVar(CVars.ResValidatePrototypeUpload), out var error,
                    out clientData, diagnostics))
            {
                if (diagnostics == null)
                    _sawmill.Error($"Failed to load prototype data. Rolled back upload before publication.\n{error}");
                else
                {
                    diagnostics.Failure = error;
                    diagnostics.Rollback = "scoped";
                }
                return false;
            }
        }
        catch (Exception e)
        {
            // Category updates and event handlers may already have changed the game world.
            if (diagnostics == null)
                _sawmill.Error($"Failed to load prototype data. Dropping upload.\n{e}");
            else
                diagnostics.Failure = e;

            var restored = TryReloadLoadedPrototypeData();
            if (diagnostics != null)
                diagnostics.Rollback = restored ? "full" : "failed";
            return false;
        }

        // Do not add a rejected upload to the replay or to the history for new players.
        LoadedPrototypes.Add(clientData);
        _combinedUploads = null;
        _replay.RecordReplayMessage(new ReplayPrototypeUploadMsg { PrototypeData = clientData });
        if (diagnostics == null)
            _sawmill.Info("Loaded adminbus prototype data.");
        return true;
    }

    // Keep each upload's anchors, document boundaries and flow sequences independent.
    internal string CombinedUploads()
    {
        if (LoadedPrototypes.Count == 1)
            return LoadedPrototypes[0];
        if (_combinedUploads != null)
            return _combinedUploads;

        var result = new StringBuilder();
        foreach (var upload in LoadedPrototypes)
        {
            var parser = new Parser(new StringReader(upload));
            parser.Consume<StreamStart>();
            if (!parser.TryConsume<DocumentStart>(out var start))
                continue;

            if (result.Length > 0)
            {
                result.Append('\n');
                if (start!.IsImplicit)
                    result.Append("---\n");
            }
            result.Append(upload);
        }

        return _combinedUploads = result.ToString();
    }

    private bool TryReloadLoadedPrototypeData()
    {
        try
        {
            var start = Stopwatch.GetTimestamp();
            _prototypeManager.Reset();
            var reset = Stopwatch.GetElapsedTime(start);
            if (NetManager.IsServer && reset.TotalMilliseconds >= 100)
                _sawmill.Warning($"Prototype upload rollback: full reset={reset.TotalMilliseconds:F2} ms, uploads to replay={LoadedPrototypes.Count}");

            if (LoadedPrototypes.Count == 0 || _prototypeManager.TryLoadUpload(CombinedUploads(),
                    _cfg.GetCVar(CVars.ResValidatePrototypeUpload), out var error, out _))
                return true;

            _sawmill.Error($"Failed to reload accepted prototype data.\n{error}");
        }
        catch (Exception e)
        {
            _sawmill.Error($"Failed to reload accepted prototype data.\n{e}");
        }

        return false;
    }

    internal void OnStartReplayRecording(MappingDataNode metadata, List<object> events)
    {
        // The stock replay loader consumes initial upload events in reverse order.
        if (LoadedPrototypes.Count != 0)
            events.Add(new ReplayPrototypeUploadMsg { PrototypeData = CombinedUploads() });
    }
    // SCM-end
}
