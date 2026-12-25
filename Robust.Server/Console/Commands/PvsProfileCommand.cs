// Mono Start
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.IoC;

namespace Robust.Server.Console.Commands;

internal sealed partial class PvsProfileCommand : LocalizedEntityCommands
{
    [Dependency] private PvsSystem _pvs = default!;
    [Dependency] private IConfigurationManager _config = default!;

    public override string Command => "pvsprofile";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player != null)
        {
            shell.WriteError(Loc.GetString("cmd-pvsprofile-server"));
            return;
        }

        if (args.Length != 0)
        {
            if (args.Length != 1 || !int.TryParse(args[0], out var seconds) || seconds is < 0 or > 300)
            {
                shell.WriteError(Help);
                return;
            }

            if (seconds > 0 && !_config.GetCVar(CVars.MetricsEnabled))
            {
                shell.WriteError(Loc.GetString("cmd-pvsprofile-metrics"));
                return;
            }

            _pvs.SetProfileSeconds(seconds);
        }

        var remaining = _pvs.ProfileSeconds;
        shell.WriteLine(remaining > 0
            ? Loc.GetString("cmd-pvsprofile-active", ("seconds", remaining))
            : Loc.GetString("cmd-pvsprofile-off"));
    }
}
// Mono End
