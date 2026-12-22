using System; // LuaM
using Robust.Shared.Console;
using Robust.Shared.Player; // LuaM

namespace Robust.Server.Console
{
    /// <summary>
    /// The server console shell that executes commands.
    /// </summary>
    [NotContentImplementable]
    public interface IServerConsoleHost : IConsoleHost
    {
        /// <summary>
        /// Initializes the ConsoleShell service.
        /// </summary>
        void Initialize();

        // LuaM-start
        /// <summary>Return false to reject a submitted client command before logging or parsing it.</summary>
        Func<ICommonSession, string, bool>? RemoteCommandFilter { set; }
        // LuaM-end
    }
}
