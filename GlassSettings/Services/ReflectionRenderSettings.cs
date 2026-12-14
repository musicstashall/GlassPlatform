namespace GlassSettings.Services;

using Microsoft.Win32;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

// NoiseSize is retained only to read older registry recipes; rendering ignores it.
public sealed record ReflectionRenderSettings(int ScalePercent = 100, int OpacityPercent = 100, int Softness = 0, int NoisePercent = 0, int NoiseSize = 1, int NoiseType = -1, int NoiseDensity = 50, bool Enabled = true, uint ColorRgb = 0)
{
    // Reserved values outside 24-bit RGB: the recipe stores a semantic mode, not a color snapshot.
    public const uint AccentColorSentinel = 0x01000000u;
    public const uint ThemeColorSentinel = 0x02000000u;
    public const uint DarkThemeColorRgb = 0x000000u;
    public const uint LightThemeColorRgb = 0xA0A0A0u;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesAccentColor => ColorRgb == AccentColorSentinel;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesThemeColor => ColorRgb == ThemeColorSentinel;

    public uint ResolveColorRgb(uint currentAccentRgb, bool currentThemeIsDark = false) => !Enabled ? 0u
        : UsesAccentColor ? currentAccentRgb & 0x00FFFFFFu
        : UsesThemeColor ? (currentThemeIsDark ? DarkThemeColorRgb : LightThemeColorRgb)
        : ColorRgb & 0x00FFFFFFu;

    public bool NeedsAccentRefresh(uint? renderedAccentRgb, uint currentAccentRgb) =>
        Enabled && UsesAccentColor
        && (!renderedAccentRgb.HasValue
            || (renderedAccentRgb.Value & 0x00FFFFFFu) != (currentAccentRgb & 0x00FFFFFFu));

    public bool NeedsThemeRefresh(bool? renderedThemeIsDark, bool currentThemeIsDark) =>
        Enabled && UsesThemeColor
        && (!renderedThemeIsDark.HasValue || renderedThemeIsDark.Value != currentThemeIsDark);

    public ReflectionRenderSettings Normalize() => new(
        Math.Clamp(ScalePercent, 25, 200), Math.Clamp(OpacityPercent, 0, 100), Math.Clamp(Softness, 0, 20),
        Math.Clamp(NoisePercent, 0, 100), 1, Math.Clamp(NoiseType, -1, 4), Math.Clamp(NoiseDensity, 0, 100), Enabled,
        UsesAccentColor ? AccentColorSentinel
            : UsesThemeColor ? ThemeColorSentinel
            : ColorRgb & 0x00FFFFFFu);
}

/// <summary>Independent recipes and verified publications per native display configuration.</summary>
public static class ReflectionRenderState
{
    public const string RegistryPath = @"Software\StanislavKa\GlassPlatform\GlassSettings\Textured";
    private const string AppliedKey = @"Software\Microsoft\Windows\DWM";
    private const string AppliedValueName = "CustomThemeReflection";
    public sealed record State(int Version, bool Ready, string Source, string Output, int Width, int Height,
        string SourceHash, string OutputHash, ReflectionRenderSettings Settings, string Profile = "",
        uint? RenderedAccentRgb = null, bool? RenderedThemeIsDark = null);

    public static State? Read()
    {
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            string profile = snapshot.Key;
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath + @"\Profiles\" + profile);
            var state = key?.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
            if (state is not { Version: 2, Ready: true } || state.Settings is null || state.Profile != profile
                || state.Width != snapshot.Width || state.Height != snapshot.Height
                || key?.GetValue("Ready") is not int ready || ready != 1
                || !ReflectionCanvasPath.IsCurrentUserCanvasForProfile(state.Output, profile)
                || !HasValidCanvasFile(state.Output, state.OutputHash, snapshot.Width, snapshot.Height))
                return null;
            // HKCU is user-scoped; only accept the matching SID directory, never a shared legacy path.
            return state;
        }
        catch { return null; }
    }

    // Resolve only explicit per-user profile records, never infer ownership from a PNG name.
    // Legacy outputs are readable only when that exact HKCU profile record and its output hash agree.
    public static State? ReadForOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(output)) return null;
            var fullOutput = Path.GetFullPath(output);
            if (!ReflectionCanvasPath.IsCurrentUserCanvas(fullOutput)
                && !ReflectionCanvasPath.IsLegacyCanvas(fullOutput))
                return null;
            using var root = OpenRoot();
            using var profiles = root.OpenSubKey(RegistryPath + @"\Profiles");
            if (profiles is null) return null;
            foreach (string profile in profiles.GetSubKeyNames())
            {
                if (!ReflectionCanvasPath.IsProfileKey(profile)) continue;
                using var key = profiles.OpenSubKey(profile);
                if (key?.GetValue("Ready") is not int ready || ready != 1) continue;
                var state = key.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
                if (state is not { Version: 2, Ready: true } || state.Profile != profile || state.Settings is null
                    || !ReflectionCanvasPath.IsProfileKeyForSize(profile, state.Width, state.Height)
                    || !SamePath(state.Output, fullOutput)
                    || (!ReflectionCanvasPath.IsCurrentUserCanvasForProfile(state.Output, profile)
                        && !ReflectionCanvasPath.IsLegacyCanvasForProfile(state.Output, profile))
                    || !HasValidCanvasFile(state.Output, state.OutputHash, state.Width, state.Height)) continue;
                return state;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Recipe referenced by an exact HKCU output path, without trusting the output bytes.</summary>
    public static State? ReadRecipeForOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(output)) return null;
            var fullOutput = Path.GetFullPath(output);
            if (!ReflectionCanvasPath.IsCurrentUserCanvas(fullOutput)
                && !ReflectionCanvasPath.IsLegacyCanvas(fullOutput)) return null;
            using var root = OpenRoot();
            using var profiles = root.OpenSubKey(RegistryPath + @"\Profiles");
            if (profiles is null) return null;
            foreach (string profile in profiles.GetSubKeyNames())
            {
                if (!ReflectionCanvasPath.IsProfileKey(profile)) continue;
                using var key = profiles.OpenSubKey(profile);
                var state = key?.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
                if (state is not { Version: 2, Settings: not null } || state.Profile != profile
                    || !ReflectionCanvasPath.IsProfileKeyForSize(profile, state.Width, state.Height)
                    || !SamePath(state.Output, fullOutput)
                    || (!ReflectionCanvasPath.IsCurrentUserCanvasForProfile(state.Output, profile)
                        && !ReflectionCanvasPath.IsLegacyCanvasForProfile(state.Output, profile))) continue;
                return state;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Ready canvas of the current display topology. Unlike <see cref="Read"/> this
    /// does not re-check the source file, so the applied image can still be identified
    /// after its source was deleted.
    /// </summary>
    public static State? ReadReadyProfile()
    {
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            string profile = snapshot.Key;
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath + @"\Profiles\" + profile);
            var state = key?.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
            if (state is not { Version: 2, Ready: true } || state.Settings is null || state.Profile != profile
                || state.Width != snapshot.Width || state.Height != snapshot.Height
                || key?.GetValue("Ready") is not int ready || ready != 1
                || !ReflectionCanvasPath.IsCurrentUserCanvasForProfile(state.Output, profile)
                || !HasValidCanvasFile(state.Output, state.OutputHash, snapshot.Width, snapshot.Height)) return null;
            return state;
        }
        catch { return null; }
    }

    /// <summary>
    /// Recipe of the current profile regardless of readiness: source, settings and the
    /// canvas it produced. Used when the canvas itself is missing so it can be rebuilt.
    /// A record of another profile or of another version is not returned.
    /// </summary>
    public static State? ReadProfileRecord()
    {
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            string profile = snapshot.Key;
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath + @"\Profiles\" + profile);
            var state = key?.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
            if (state is not { Version: 2 } || state.Settings is null || state.Profile != profile
                || state.Width != snapshot.Width || state.Height != snapshot.Height) return null;
            return state;
        }
        catch { return null; }
    }

    /// <summary>A valid source recipe can be rendered, or the verified legacy output can be copied safely.</summary>
    public static bool CanRegenerate(State? record) =>
        HasValidSourceRecipe(record) || CanMigrateLegacyCanvas(record);

    internal static bool HasValidSourceRecipe(State? record)
    {
        if (record is not { Version: 2, Settings: not null }
            || !ReflectionCanvasPath.IsProfileKeyForSize(record.Profile, record.Width, record.Height)
            || record.Width <= 0 || record.Height <= 0
            || !IsSha256(record.SourceHash)
            || string.IsNullOrWhiteSpace(record.Source)
            || !Path.IsPathFullyQualified(record.Source)
            || ReflectionCanvasPath.IsUnderPublishedRoot(record.Source))
            return false;
        try
        {
            ReflectionCanvasPath.EnsureNoReparsePoints(record.Source);
            return File.Exists(record.Source) && new FileInfo(record.Source).Length > 0
                && (ReflectionTextureService.IsTexture(record.Source) || SvgReflectionRenderer.IsPattern(record.Source));
        }
        catch { return false; }
    }

    private static bool CanMigrateLegacyCanvas(State? record)
    {
        if (record is not { Version: 2, Ready: true, Settings: not null }
            || !ReflectionCanvasPath.IsProfileKey(record.Profile)) return false;
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            return record.Profile == snapshot.Key && record.Width == snapshot.Width && record.Height == snapshot.Height
                && IsCurrentProfileLegacyRecord(record, snapshot.Key)
                && HasValidCanvasFile(record.Output, record.OutputHash, snapshot.Width, snapshot.Height);
        }
        catch { return false; }
    }

    /// <summary>Exact profile-record reference for a flat legacy path; does not authorize reading its bytes.</summary>
    public static bool IsLegacyProfileOutputReference(string? output) =>
        ReflectionCanvasPath.IsLegacyCanvas(output) && ReadRecipeForOutput(output) is not null;

    internal static State? ReadCurrentLegacyProfileRecord(string profile)
    {
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            if (snapshot.Key != profile) return null;
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath + @"\Profiles\" + profile);
            var state = key?.GetValue("State") is string text ? JsonSerializer.Deserialize<State>(text) : null;
            if (state is not { Version: 2, Ready: true, Settings: not null } || state.Profile != profile
                || state.Width != snapshot.Width || state.Height != snapshot.Height
                || key?.GetValue("Ready") is not int ready || ready != 1
                || !ReflectionCanvasPath.IsLegacyCanvasForProfile(state.Output, profile)) return null;
            return state;
        }
        catch { return null; }
    }

    internal static bool IsCurrentProfileLegacyRecord(State record, string profile)
    {
        try
        {
            var snapshot = ReflectionDisplayProfile.Capture();
            if (snapshot.Key != profile || record is not { Version: 2, Ready: true, Settings: not null }
                || record.Profile != profile || record.Width != snapshot.Width || record.Height != snapshot.Height
                || !ReflectionCanvasPath.IsLegacyCanvasForProfile(record.Output, profile)) return false;
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath + @"\Profiles\" + profile);
            if (key?.GetValue("Ready") is not int ready || ready != 1
                || key.GetValue("State") is not string text) return false;
            var stored = JsonSerializer.Deserialize<State>(text);
            return stored is { Version: 2, Ready: true, Settings: not null } && stored.Profile == profile
                && ReflectionCanvasPath.IsLegacyCanvasForProfile(stored.Output, profile)
                && SamePath(stored.Output, record.Output)
                && stored.Source == record.Source && stored.SourceHash == record.SourceHash
                && stored.OutputHash == record.OutputHash && stored.Width == record.Width && stored.Height == record.Height
                && stored.Settings.Normalize() == record.Settings.Normalize();
        }
        catch { return false; }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');

    private static bool SamePath(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(first, second, StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>Must match Native's PNG signature, IHDR dimensions, size limit, and SHA256 checks.</summary>
    internal static bool HasValidCanvasFile(string? path, string? expectedHash, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !IsSha256(expectedHash) || width <= 0 || height <= 0) return false;
        try
        {
            ReflectionCanvasPath.EnsureNoReparsePoints(path);
            using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65536, FileOptions.SequentialScan);
            if (image.Length is < 24 or > 67108864) return false;
            Span<byte> header = stackalloc byte[24];
            image.ReadExactly(header);
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (!header[..8].SequenceEqual(signature)
                || BinaryPrimitives.ReadUInt32BigEndian(header[8..12]) != 13
                || !header[12..16].SequenceEqual("IHDR"u8)
                || BinaryPrimitives.ReadUInt32BigEndian(header[16..20]) != (uint)width
                || BinaryPrimitives.ReadUInt32BigEndian(header[20..24]) != (uint)height)
                return false;
            image.Position = 0;
            var actualHash = Convert.ToHexString(SHA256.HashData(image));
            return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static ReflectionRenderSettings Settings => (ReadProfileRecord()?.Settings ?? new()).Normalize();

    public static void Invalidate(string? profile = null)
    {
        string profileKey = profile ?? ReflectionDisplayProfile.Capture().Key;
        var previous = ReadProfileRecord();
        var invalid = previous is not null && previous.Profile == profileKey
            ? previous with { Ready = false }
            : new State(2, false, "", "", 0, 0, "", "", new(), profileKey);
        Write(invalid);
    }

    public static void Save(string source, string output, int width, int height, string sourceHash,
        string outputHash, ReflectionRenderSettings settings, string? profile = null, uint? renderedAccentRgb = null,
        bool? renderedThemeIsDark = null)
    {
        var profileKey = profile ?? ReflectionDisplayProfile.Capture().Key;
        if (!ReflectionCanvasPath.IsCurrentUserCanvasForProfile(output, profileKey))
            throw new ArgumentException("Reflection output must use the current user's SID directory and profile key.", nameof(output));
        var normalized = settings.Normalize();
        var accentRgb = normalized.Enabled && normalized.UsesAccentColor && renderedAccentRgb.HasValue
            ? renderedAccentRgb.Value & 0x00FFFFFFu
            : (uint?)null;
        var themeIsDark = normalized.Enabled && normalized.UsesThemeColor
            ? renderedThemeIsDark
            : (bool?)null;
        Write(new(2, true, source, Path.GetFullPath(output), width, height, sourceHash, outputHash,
            normalized, profileKey, accentRgb, themeIsDark));
    }

    public static bool IsManagedOutput(string? output)
    {
        try
        {
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath);
            return key?.GetValue("Managed") is int managed && managed == 1
                && string.Equals(key.GetValue("ManagedOutput") as string ?? "", output ?? "", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void MarkManaged(string output)
    {
        var state = Read();
        if (state is null || !string.Equals(state.Output, output, StringComparison.OrdinalIgnoreCase)) return;
        using var root = OpenRoot();
        using var key = root.CreateSubKey(RegistryPath, writable: true);
        key.SetValue("ManagedOutput", output, RegistryValueKind.String);
        key.SetValue("Managed", 1, RegistryValueKind.DWord);
        _ = PostMessage(new IntPtr(0xFFFF), RegisterWindowMessage("GlassPlatform.ReflectionProfileChanged.V1"), IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// Writes the verified ready canvas of the current profile as the applied value and
    /// re-asserts ownership. Only our own published PNG is used. Returns true when the
    /// applied value actually changed.
    /// </summary>
    public static bool AdoptReadyProfile()
    {
        var snapshot = ReflectionDisplayProfile.Capture();
        var state = ReadReadyProfile();
        if (state is null || state.Profile != snapshot.Key) return false;
        // Published canvases live in ProgramData; a record pointing elsewhere is foreign.
        if (!ReflectionCanvasPath.IsCurrentUserCanvasForProfile(state.Output, snapshot.Key)
            || !File.Exists(state.Output)) return false;
        try
        {
            using var image = File.OpenRead(state.Output);
            if (Convert.ToHexString(SHA256.HashData(image)) != state.OutputHash) return false;
        }
        catch { return false; }
        try
        {
            // Value first, ownership after: Read() must resolve the profile it points at.
            var changed = ApplyAppliedValue(state.Output);
            using var root = OpenRoot();
            using var key = root.CreateSubKey(RegistryPath, writable: true);
            key.SetValue("ManagedOutput", state.Output, RegistryValueKind.String);
            key.SetValue("Managed", 1, RegistryValueKind.DWord);
            return changed;
        }
        catch { return false; }
    }

    /// <summary>
    /// Nothing of ours exists for the current profile: drop the applied value so
    /// OpenGlass falls back to its own default reflection, as if no texture was ever
    /// selected. The published PNGs and the recipe records stay on disk.
    /// </summary>
    public static bool ClearAppliedProfile(string? active)
    {
        if (string.IsNullOrWhiteSpace(active)
            || (!ReflectionProfilePolicy.IsPublishedCanvas(active)
                && !ReflectionProfilePolicy.IsLegacyRepairCandidate(active))) return false;
        try
        {
            // Recheck the live HKCU value so a concurrent external selection is never cleared.
            if (!SamePath(ReadAppliedValue(), active)) return false;
            var changed = ApplyAppliedValue(null);
            if (!changed) return false;
            using var root = OpenRoot();
            using var key = root.CreateSubKey(RegistryPath, writable: true);
            key.SetValue("ManagedOutput", "", RegistryValueKind.String);
            key.SetValue("Managed", 0, RegistryValueKind.DWord);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Writes or removes the applied value. Callers notify OpenGlass and resync the
    /// session baseline; this method only performs the registry mutation.
    /// Returns true when the applied value actually changed.
    /// </summary>
    private static string ReadAppliedValue()
    {
        using var dwm = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AppliedKey);
        return dwm?.GetValue(AppliedValueName) as string ?? "";
    }

    private static bool ApplyAppliedValue(string? output)
    {
        using var dwm = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AppliedKey, writable: true);
        if (dwm is null) return false;
        var current = dwm.GetValue(AppliedValueName) as string ?? "";
        if (string.Equals(current, output ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(output)) dwm.DeleteValue(AppliedValueName, throwOnMissingValue: false);
        else dwm.SetValue(AppliedValueName, output, RegistryValueKind.String);
        return true;
    }

    public static void ReleaseManagement()
    {
        using var root = OpenRoot();
        using var key = root.OpenSubKey(RegistryPath, writable: true);
        key?.SetValue("Managed", 0, RegistryValueKind.DWord);
    }

    public sealed record ProfileSnapshot(string ProfileName, string StateJson, string Output, string OutputHash, int Ready);

    public sealed record RevertSnapshot(
        int? Managed,
        string? ManagedOutput,
        IReadOnlyList<ProfileSnapshot> Profiles);

    /// <summary>Снимает состояние профилей <see cref="ReflectionRenderState"/> перед очисткой при выключении тумблера.</summary>
    public static RevertSnapshot? CaptureRevertSnapshot()
    {
        try
        {
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath, writable: false);
            if (key is null)
                return null;

            var managed = key.GetValue("Managed") is int m ? m : (int?)null;
            var managedOutput = key.GetValue("ManagedOutput") as string;
            var profiles = new List<ProfileSnapshot>();

            using var profilesKey = key.OpenSubKey("Profiles", writable: false);
            if (profilesKey is not null)
            {
                foreach (var name in profilesKey.GetSubKeyNames())
                {
                    if (!ReflectionCanvasPath.IsProfileKey(name))
                        continue;
                    using var pKey = profilesKey.OpenSubKey(name, writable: false);
                    if (pKey is null)
                        continue;
                    var stateJson = pKey.GetValue("State") as string;
                    var output = pKey.GetValue("Output") as string;
                    var outputHash = pKey.GetValue("OutputHash") as string;
                    var ready = pKey.GetValue("Ready") is int r ? r : 0;
                    if (!string.IsNullOrEmpty(stateJson) && !string.IsNullOrEmpty(output) && !string.IsNullOrEmpty(outputHash))
                        profiles.Add(new ProfileSnapshot(name, stateJson, output, outputHash, ready));
                }
            }

            if (managed is null && string.IsNullOrEmpty(managedOutput) && profiles.Count == 0)
                return null;

            return new RevertSnapshot(managed, managedOutput, profiles);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Восстанавливает <see cref="ReflectionRenderState"/> после отката сессии (<c>SettingsSession.Revert</c>).</summary>
    public static void RestoreFromRevertSnapshot(RevertSnapshot snapshot)
    {
        try
        {
            using var root = OpenRoot();
            using var key = root.CreateSubKey(RegistryPath, writable: true);
            if (snapshot.Managed.HasValue)
                key.SetValue("Managed", snapshot.Managed.Value, RegistryValueKind.DWord);
            if (snapshot.ManagedOutput is not null)
                key.SetValue("ManagedOutput", snapshot.ManagedOutput, RegistryValueKind.String);

            foreach (var profile in snapshot.Profiles)
            {
                using var pKey = root.CreateSubKey(RegistryPath + @"\Profiles\" + profile.ProfileName, writable: true);
                pKey.SetValue("State", profile.StateJson, RegistryValueKind.String);
                pKey.SetValue("Output", profile.Output, RegistryValueKind.String);
                pKey.SetValue("OutputHash", profile.OutputHash, RegistryValueKind.String);
                pKey.SetValue("Ready", profile.Ready, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("ReflectionRenderState restore failed: {0}", ex.Message);
        }
    }

    /// <summary>Сбрасывает все записи профилей и владение отражением при выключении тумблера.</summary>
    public static void ClearAllProfiles()
    {
        try
        {
            using var root = OpenRoot();
            using var key = root.OpenSubKey(RegistryPath, writable: true);
            if (key is null)
                return;

            key.SetValue("Managed", 0, RegistryValueKind.DWord);
            key.SetValue("ManagedOutput", "", RegistryValueKind.String);
            key.DeleteSubKeyTree("Profiles", throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("ReflectionRenderState clear failed: {0}", ex.Message);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static RegistryKey OpenRoot() => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,
        Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32);

    private static void Write(State state)
    {
        using var root = OpenRoot();
        using var key = root.CreateSubKey(RegistryPath + @"\Profiles\" + state.Profile, writable: true);
        key.SetValue("Ready", 0, RegistryValueKind.DWord);
        // A single REG_SZ avoids torn reads of many independently written parameter values.
        key.SetValue("State", JsonSerializer.Serialize(state), RegistryValueKind.String);
        key.SetValue("Output", state.Output, RegistryValueKind.String);
        key.SetValue("OutputHash", state.OutputHash, RegistryValueKind.String);
        key.SetValue("Ready", state.Ready ? 1 : 0, RegistryValueKind.DWord);
    }
}
