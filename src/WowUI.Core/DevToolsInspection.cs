using System.Diagnostics.CodeAnalysis;

namespace WowUI.Core;

/// <summary>
/// Compile-time and runtime feature switch controlling zero-reflection F12 DevTools component inspection metadata.
/// Trimming and Native AOT builds can set the <c>WowUI.DevTools.IsSupported</c> MSBuild runtime host configuration
/// switch to <see langword="false"/> so ILLink / ILC eliminates all generated inspection bodies.
/// </summary>
public static class WowDevToolsFeature
{
    /// <summary>
    /// <see cref="AppContext"/> and <see cref="FeatureSwitchDefinitionAttribute"/> switch name controlling DevTools metadata support.
    /// </summary>
    public const string SwitchName = "WowUI.DevTools.IsSupported";
#if DEBUG
    private const bool DefaultEnabled = true;
#else
    private const bool DefaultEnabled = false;
#endif

    /// <summary>
    /// Gets a value indicating whether DevTools component inspection and live property editing are enabled.
    /// Defaults to <see langword="true"/> in <c>DEBUG</c> builds and <see langword="false"/> in <c>RELEASE</c> builds
    /// unless explicitly overridden via <see cref="AppContext.SetSwitch(string, bool)"/> or trimmer feature switches.
    /// </summary>
    [FeatureSwitchDefinition(SwitchName)]
    public static bool IsSupported =>
        AppContext.TryGetSwitch(SwitchName, out var enabled) ? enabled : DefaultEnabled;
}

/// <summary>
/// Identifies the inline editor widget kind used by F12 DevTools to inspect and mutate a component property without reflection.
/// </summary>
public enum DevToolsPropertyEditorKind : byte
{
    /// <summary>Read-only summary display for delegates, slots, complex objects, or generic parameters.</summary>
    ReadOnly = 0,

    /// <summary>Single-line text editor for <see cref="string"/> properties and signals.</summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches the official zero-reflection AOT DevToolsPropertyEditorKind contract.")]
    String = 1,

    /// <summary>Boolean toggle editor for <see cref="bool"/> and <c>bool?</c> properties and signals.</summary>
    Bool = 2,

    /// <summary>Integral numeric editor for signed and unsigned integer primitives and their nullable forms.</summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches the official zero-reflection AOT DevToolsPropertyEditorKind contract.")]
    Integer = 3,

    /// <summary>Floating-point / decimal numeric editor (accepting optional <c>px</c> suffix) for <see cref="float"/>, <see cref="double"/>, and <see cref="decimal"/>.</summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Matches the official zero-reflection AOT DevToolsPropertyEditorKind contract.")]
    Float = 4,

    /// <summary>CSS hex / RGBA color swatch and text editor for <c>WowUI.Style.ColorRgba</c>.</summary>
    Color = 5,

    /// <summary>Discrete option selector populated with compile-time enum member names.</summary>
    Enum = 6
}

/// <summary>
/// Snapshot of a single component parameter or reactive <c>Signal&lt;T&gt;</c> exposed to F12 DevTools without runtime reflection.
/// </summary>
/// <param name="Name">Declared C# property or signal member name.</param>
/// <param name="TypeName">Display C# type name as written in component source.</param>
/// <param name="Category">Origin category (for example <c>"@param"</c> or <c>"Signal"</c>).</param>
/// <param name="EditorKind">Inline editor widget classification.</param>
/// <param name="Value">Formatted current value string.</param>
/// <param name="DefaultValue">Optional declared default expression from source, or <see langword="null"/>.</param>
/// <param name="IsReadOnly">Whether the property cannot be mutated from DevTools.</param>
/// <param name="IsModified">Whether the property has been modified at runtime through DevTools.</param>
/// <param name="EnumOptions">Ordered enum member names when <paramref name="EditorKind"/> is <see cref="DevToolsPropertyEditorKind.Enum"/>.</param>
/// <param name="SourceFile">Originating <c>.wowui</c> or code-behind source file path when available.</param>
/// <param name="SourceLine">1-based originating declaration line number, or <c>0</c> when unknown.</param>
public readonly record struct DevToolsComponentProperty(
    string Name,
    string TypeName,
    string Category,
    DevToolsPropertyEditorKind EditorKind,
    string Value,
    string? DefaultValue = null,
    bool IsReadOnly = false,
    bool IsModified = false,
    string[]? EnumOptions = null,
    string? SourceFile = null,
    int SourceLine = 0);

/// <summary>
/// Zero-reflection component inspection and live property mutation contract implemented by source-generated <c>.wowui</c> components.
/// </summary>
public interface IDevToolsInspectableComponent
{
    /// <summary>Gets the simple component name (for example <c>"AntButton"</c>).</summary>
    string DevToolsComponentName { get; }

    /// <summary>Gets the originating <c>.wowui</c> source file path when <see cref="WowDevToolsFeature.IsSupported"/> is enabled; otherwise <see langword="null"/>.</summary>
    string? DevToolsSourceFile { get; }

    /// <summary>Gets the 1-based line number of the component declaration in <see cref="DevToolsSourceFile"/>.</summary>
    int DevToolsSourceLine { get; }

    /// <summary>Appends snapshots of all inspectable parameters and top-level signals on this component into <paramref name="destination"/>.</summary>
    /// <param name="destination">Destination list receiving property snapshots.</param>
    void CollectDevToolsProperties(List<DevToolsComponentProperty> destination);

    /// <summary>Attempts to parse <paramref name="rawValue"/> and assign it to the inspectable property or signal named <paramref name="name"/>.</summary>
    /// <param name="name">Exact ordinal property or signal name to update.</param>
    /// <param name="rawValue">Raw string value entered in DevTools.</param>
    /// <param name="error">Human-readable validation or parse error when returning <see langword="false"/>; <see langword="null"/> on success.</param>
    /// <returns><see langword="true"/> when the property was updated; otherwise <see langword="false"/>.</returns>
    bool TrySetDevToolsProperty(string name, string rawValue, out string? error);
}

/// <summary>
/// Shared zero-reflection parsing, formatting, and modification-tracking helpers called by source-generated
/// <see cref="IDevToolsInspectableComponent"/> implementations to minimize Native AOT code size across component libraries.
/// </summary>
public static class DevToolsInspectionHelpers
{
    private static System.Runtime.CompilerServices.ConditionalWeakTable<object, HashSet<string>>? s_modified;

    /// <summary>Returns the set of DevTools-modified property names for <paramref name="component"/>, or <see langword="null"/> if unmodified.</summary>
    public static HashSet<string>? GetModifiedSet(object component)
        => s_modified is not null && s_modified.TryGetValue(component, out var set) ? set : null;

    /// <summary>Marks <paramref name="propertyName"/> on <paramref name="component"/> as modified during the current DevTools session.</summary>
    public static void MarkModified(object component, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(propertyName);
        var table = Volatile.Read(ref s_modified);
        if (table is null)
        {
            var created = new System.Runtime.CompilerServices.ConditionalWeakTable<object, HashSet<string>>();
            table = Interlocked.CompareExchange(ref s_modified, created, null) ?? created;
        }
        table.GetValue(component, static _ => new HashSet<string>(StringComparer.Ordinal)).Add(propertyName);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="trimmed"/> represents a null literal.</summary>
    public static bool IsNullToken(string trimmed)
        => trimmed.Length == 0
        || string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trimmed, "(null)", StringComparison.OrdinalIgnoreCase);

    /// <summary>Strips an optional trailing <c>px</c> unit suffix from a numeric input string.</summary>
    public static string StripPxSuffix(string trimmed)
        => trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^2].TrimEnd()
            : trimmed;

    /// <summary>Parses a boolean value (<c>true</c>/<c>false</c>/<c>1</c>/<c>0</c>).</summary>
    public static bool TryParseBool(string? raw, out bool value)
    {
        var t = (raw ?? string.Empty).Trim();
        if (string.Equals(t, "true", StringComparison.OrdinalIgnoreCase) || t == "1") { value = true; return true; }
        if (string.Equals(t, "false", StringComparison.OrdinalIgnoreCase) || t == "0") { value = false; return true; }
        value = false;
        return false;
    }

    /// <summary>Parses a nullable boolean value.</summary>
    public static bool TryParseNullableBool(string? raw, out bool? value)
    {
        var t = (raw ?? string.Empty).Trim();
        if (IsNullToken(t)) { value = null; return true; }
        if (TryParseBool(t, out var b)) { value = b; return true; }
        value = null;
        return false;
    }

    /// <summary>Parses a 32-bit integer using invariant culture.</summary>
    public static bool TryParseInt32(string? raw, out int value)
        => int.TryParse((raw ?? string.Empty).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>Parses a nullable 32-bit integer using invariant culture.</summary>
    public static bool TryParseNullableInt32(string? raw, out int? value)
    {
        var t = (raw ?? string.Empty).Trim();
        if (IsNullToken(t)) { value = null; return true; }
        if (int.TryParse(t, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v)) { value = v; return true; }
        value = null;
        return false;
    }

    /// <summary>Parses a single-precision float (with optional <c>px</c> suffix) using invariant culture.</summary>
    public static bool TryParseSingle(string? raw, out float value)
        => float.TryParse(StripPxSuffix((raw ?? string.Empty).Trim()), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>Parses a nullable single-precision float (with optional <c>px</c> suffix) using invariant culture.</summary>
    public static bool TryParseNullableSingle(string? raw, out float? value)
    {
        var t = (raw ?? string.Empty).Trim();
        if (IsNullToken(t)) { value = null; return true; }
        if (float.TryParse(StripPxSuffix(t), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) { value = v; return true; }
        value = null;
        return false;
    }

    /// <summary>Parses a double-precision float (with optional <c>px</c> suffix) using invariant culture.</summary>
    public static bool TryParseDouble(string? raw, out double value)
        => double.TryParse(StripPxSuffix((raw ?? string.Empty).Trim()), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>Parses a nullable double-precision float (with optional <c>px</c> suffix) using invariant culture.</summary>
    public static bool TryParseNullableDouble(string? raw, out double? value)
    {
        var t = (raw ?? string.Empty).Trim();
        if (IsNullToken(t)) { value = null; return true; }
        if (double.TryParse(StripPxSuffix(t), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) { value = v; return true; }
        value = null;
        return false;
    }
}
