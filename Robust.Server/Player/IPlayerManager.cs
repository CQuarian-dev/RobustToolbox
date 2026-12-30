using System.Collections.Generic; // SCM
using Robust.Shared.Input;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Robust.Server.Player;

/// <summary>
///     Manages each players session when connected to the server.
/// </summary>
[NotContentImplementable]
public interface IPlayerManager : ISharedPlayerManager
{
    BoundKeyMap KeyMap { get; }

    internal void MarkPlayerResourcesSent(INetChannel channel);

    // SCM-start
    /// <summary>Copy the current session snapshot into reusable caller-owned storage.</summary>
    internal void CopySessions(List<ICommonSession> destination);
    // SCM-end
}
