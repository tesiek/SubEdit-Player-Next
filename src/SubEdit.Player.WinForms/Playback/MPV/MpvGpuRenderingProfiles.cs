using System.Diagnostics;
using SubEdit.Player.Core.Configuration;

namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>Applies rendering profiles against the defaults of the loaded libmpv binary.</summary>
internal sealed class MpvGpuRenderingProfiles(IntPtr context)
{
    // Options written by the bundled mpv profiles in etc/builtin.conf.
    private static readonly string[] FastOptions =
    [
        "scale", "dscale", "dither", "correct-downscaling", "linear-downscaling",
        "sigmoid-upscaling", "hdr-compute-peak", "allow-delayed-peak-detect"
    ];
    private static readonly string[] HighQualityOptions =
        ["scale", "scale-antiring", "hdr-peak-percentile", "hdr-contrast-recovery"];
    private static readonly (string Name, string Value)[] BalancedOverrides =
    [
        ("scale", "bilinear"), ("cscale", "bilinear"),
        ("dither", "ordered"), ("hdr-compute-peak", "auto")
    ];

    private static readonly string[] BalancedOptions =
        FastOptions.Concat(BalancedOverrides.Select(option => option.Name)).Distinct().ToArray();
    private static readonly string[] OptionNames = BalancedOptions.Union(HighQualityOptions).ToArray();

    private readonly Dictionary<string, string> _defaults = ReadOptions(context);

    internal bool TryApply(MpvGpuProfile profile)
    {
        var before = ReadOptions(context);
        // The native commands only overwrite the options contained in their profile.
        // Reset the options they won't touch to avoid carrying over the previous profile.
        var applied = profile switch
        {
            MpvGpuProfile.Fast => Restore(_defaults, before, FastOptions) && ApplyNative("fast"),
            MpvGpuProfile.Balanced => Restore(_defaults, before, BalancedOptions) &&
                ApplyNative("fast") && BalancedOverrides.All(option => Set(option.Name, option.Value)),
            MpvGpuProfile.Default => Restore(_defaults, before, []),
            MpvGpuProfile.HighQuality => Restore(_defaults, before, HighQualityOptions) && ApplyNative("high-quality"),
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };

        if (!applied)
        {
            Restore(before, ReadOptions(context), []);
        }
        return applied;
    }

    internal static Dictionary<string, string> ReadOptions(IntPtr context) =>
        OptionNames.ToDictionary(name => name, name => MpvNative.GetPropertyString(context, $"options/{name}") ??
            throw new InvalidOperationException($"Nie można odczytać opcji renderowania libmpv: {name}."));

    private bool Restore(
        IReadOnlyDictionary<string, string> target, IReadOnlyDictionary<string, string> current, IEnumerable<string> excluded)
    {
        var success = true;
        foreach (var (name, value) in target)
        {
            if (value != current[name] && !excluded.Contains(name))
            {
                success &= Set(name, value);
            }
        }
        return success;
    }

    private bool ApplyNative(string name) => Check(MpvNative.Command(context, "apply-profile", name), name);

    private bool Set(string name, string value) =>
        Check(MpvNative.SetPropertyString(context, $"options/{name}", value), name);

    private static bool Check(int result, string name)
    {
        if (result >= 0)
        {
            return true;
        }
        Debug.WriteLine($"libmpv rendering profile ({name}): {MpvNative.GetErrorString(result)}");
        return false;
    }
}
