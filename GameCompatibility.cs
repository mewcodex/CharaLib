using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;

namespace CharaLib;

internal static class GameCompatibility
{
    internal const string Stable = "0.111.1";
    internal const string Beta = "0.114.0";

    private static readonly Func<ProgressState, ModelId>? ReadPreferred =
        AccessTools.PropertyGetter(typeof(ProgressState), "PreferredStandardCharacter") is { } getter
            ? AccessTools.MethodDelegate<Func<ProgressState, ModelId>>(getter)
            : null;

    internal static string? CurrentVersion => ReleaseInfoManager.Instance.ReleaseInfo?.Version?.TrimStart('v');

    internal static bool Supports(string? version) => version is Stable or Beta;

    internal static string LibraryPath => CurrentVersion == Stable
        ? "user://character-cards-" + Stable
        : "user://character-cards";

    internal static ModelId PreferredCharacter =>
        ReadPreferred?.Invoke(SaveManager.Instance.Progress) ?? ModelId.none;
}
