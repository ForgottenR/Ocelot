using Dalamud.Plugin.Services;
using Ocelot.Services.PluginStatus;

namespace Ocelot.Rotation.Services.BossMod;

public sealed class BossModNativeAiBackend(ICommandManager commands, IPluginStatus plugins) : ICombatAiBackend
{
    public CombatAiKind Kind => CombatAiKind.BmrNative;

    public void EnsurePresets()
    {
    }

    public void Enable(CombatActivity activity)
    {
        if (plugins.IsLoaded("AEAssistV3"))
        {
            commands.ProcessCommand("/aeTargetSelector off");
            commands.ProcessCommand("/aepull off");
        }

        commands.ProcessCommand("/bmrai on");
    }

    public void Disable() => commands.ProcessCommand("/bmrai off");

    public void Refresh()
    {
    }

    public void Teardown() => Disable();
}
