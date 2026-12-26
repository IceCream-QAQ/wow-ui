using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using WowUI.Compiler.Core;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.PreviewHost;

/// <summary>
/// Discovers, snapshots, mutates, and restores component <c>@param</c> properties and reactive <c>Signal&lt;T&gt;</c>
/// states across both <c>LIVE</c> runtime instances (via zero-reflection <see cref="IDevToolsInspectableComponent"/>
/// plus reflection augmentation) and zero-build <c>STATIC AST</c> documents.
/// </summary>
internal static partial class PreviewPropsInspector
{
    private static readonly HashSet<string> ExcludedPropertyNames = new(StringComparer.Ordinal)
    {
        nameof(WowComponent.RootNode),
        nameof(WowComponent.MountedChildren),
        nameof(WowComponent.DefaultSlot),
        "ActiveStyleSheet",
        "OverlayManager",
        "Overlays",
        "FocusManager",
        "Pipeline",
        "Config",
        "ActiveOverlay",
        "VirtualList",
        "FileDialogService",
        "Clipboard",
        "ImeBridge",
        "TextMeasurer",
        "DevToolsComponentName",
        "DevToolsSourceFile",
        "DevToolsSourceLine"
    };

    [GeneratedRegex(@"(?:public|private|protected|internal)?\s*(?:readonly\s+)?Signal<([^>]+)>\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\{\s*get;\s*\}\s*=\s*|=>\s*|=\s*)new(?:\s*<[^>]+>)?\s*\(\s*(""(?:[^""\\]|\\.)*""|[^)\r\n;]+)\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptSignalRegex();

    public static IReadOnlyList<PreviewPropDescriptor> CollectProps(
        WowComponent? liveComponent,
        WowUiDocument? doc,
        OverlayExternalFileResolver resolver,
        IReadOnlyDictionary<string, string> userOverrides)
    {
        if (liveComponent is not null)
        {
            return CollectLiveProps(liveComponent, doc, userOverrides);
        }

        if (doc is not null)
        {
            return CollectStaticAstProps(doc, resolver, userOverrides);
        }

        return Array.Empty<PreviewPropDescriptor>();
    }

    private static List<PreviewPropDescriptor> CollectLiveProps(
        WowComponent instance,
        WowUiDocument? doc,
        IReadOnlyDictionary<string, string> userOverrides)
    {
        var results = new List<PreviewPropDescriptor>(12);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        // 1. Primary zero-reflection IDevToolsInspectableComponent source-generated metadata
        if (instance is IDevToolsInspectableComponent inspectable)
        {
            var generatedList = new List<DevToolsComponentProperty>(12);
            try
            {
                inspectable.CollectDevToolsProperties(generatedList);
            }
            catch
            {
                // Ignore partial inspection errors.
            }

            for (var i = 0; i < generatedList.Count; i++)
            {
                var p = generatedList[i];
                if (string.IsNullOrWhiteSpace(p.Name) || ExcludedPropertyNames.Contains(p.Name)) continue;
                if (p.EditorKind == DevToolsPropertyEditorKind.ReadOnly) continue;

                var normalizedVal = p.Value ?? string.Empty;
                if (p.EditorKind == DevToolsPropertyEditorKind.Bool)
                {
                    if (string.Equals(normalizedVal, "true", StringComparison.OrdinalIgnoreCase)) normalizedVal = "true";
                    else if (string.Equals(normalizedVal, "false", StringComparison.OrdinalIgnoreCase)) normalizedVal = "false";
                }

                seenNames.Add(p.Name);
                results.Add(new PreviewPropDescriptor(
                    Name: p.Name,
                    TypeName: p.TypeName,
                    Category: string.IsNullOrEmpty(p.Category) ? "@param" : p.Category,
                    EditorKind: MapEditorKind(p.EditorKind),
                    Value: normalizedVal,
                    DefaultValue: p.DefaultValue,
                    IsReadOnly: p.IsReadOnly,
                    IsModified: p.IsModified || userOverrides.ContainsKey(p.Name),
                    EnumOptions: p.EnumOptions,
                    SourceLine: p.SourceLine));
            }
        }

        // 2. Reflection augmentation for code-behind / base-class / pre-compiled library properties & Signal<T> members
        var paramLines = new Dictionary<string, (int Line, string? DefaultExpr)>(StringComparer.Ordinal);
        if (doc is not null)
        {
            for (var i = 0; i < doc.Params.Count; i++)
            {
                var dp = doc.Params[i];
                paramLines[dp.PropertyName] = (dp.Span.StartLine, dp.DefaultExpression);
            }
        }

        var props = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        for (var i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            if (seenNames.Contains(prop.Name) || ExcludedPropertyNames.Contains(prop.Name)) continue;
            if (!prop.CanRead || prop.GetIndexParameters().Length != 0) continue;
            if (prop.PropertyType == typeof(NodeId) ||
                prop.PropertyType == typeof(PortalOverlayManager) ||
                prop.PropertyType == typeof(FocusManager) ||
                prop.PropertyType == typeof(RenderFramePipeline) ||
                typeof(Delegate).IsAssignableFrom(prop.PropertyType) ||
                prop.Name.EndsWith("Node", StringComparison.Ordinal) ||
                prop.Name.EndsWith("Slot", StringComparison.Ordinal))
            {
                continue;
            }

            // Unwrap Signal<T> properties (e.g. `public Signal<int> ClickCount { get; }`)
            if (TryUnwrapWritableSignalType(prop.PropertyType, out var sigInnerType) && sigInnerType is not null)
            {
                if (!TryClassifyClrType(sigInnerType, out var sigKind, out var sigTypeName, out var sigEnumOpts))
                {
                    continue;
                }

                var sigValStr = ReadSignalValueAsString(instance, prop);
                seenNames.Add(prop.Name);
                results.Add(new PreviewPropDescriptor(
                    Name: prop.Name,
                    TypeName: sigTypeName,
                    Category: "Signal",
                    EditorKind: sigKind,
                    Value: sigValStr,
                    DefaultValue: null,
                    IsReadOnly: false,
                    IsModified: userOverrides.ContainsKey(prop.Name),
                    EnumOptions: sigEnumOpts,
                    SourceLine: 0));
                continue;
            }

            if (!prop.CanWrite)
            {
                continue;
            }

            if (!TryClassifyClrType(prop.PropertyType, out var kind, out var displayType, out var enumOptions))
            {
                continue;
            }

            string currentVal;
            try
            {
                currentVal = FormatClrValue(prop.GetValue(instance), prop.PropertyType);
            }
            catch
            {
                continue;
            }

            paramLines.TryGetValue(prop.Name, out var meta);
            seenNames.Add(prop.Name);
            results.Add(new PreviewPropDescriptor(
                Name: prop.Name,
                TypeName: displayType,
                Category: paramLines.ContainsKey(prop.Name) ? "@param" : "Property",
                EditorKind: kind,
                Value: currentVal,
                DefaultValue: meta.DefaultExpr,
                IsReadOnly: false,
                IsModified: userOverrides.ContainsKey(prop.Name),
                EnumOptions: enumOptions,
                SourceLine: meta.Line));
        }

        return results;
    }

    private static List<PreviewPropDescriptor> CollectStaticAstProps(
        WowUiDocument doc,
        OverlayExternalFileResolver resolver,
        IReadOnlyDictionary<string, string> userOverrides)
    {
        var convertedOverrides = ConvertStringOverridesForScope(userOverrides);
        var scope = PreviewExpressionEvaluator.BuildScope(doc, resolver, convertedOverrides);
        var results = new List<PreviewPropDescriptor>(doc.Params.Count + 4);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < doc.Params.Count; i++)
        {
            var p = doc.Params[i];
            if (!TryClassifyTypeSyntax(p.TypeName, out var kind))
            {
                continue;
            }

            seen.Add(p.PropertyName);
            var currentStr = scope.TryGet(p.PropertyName, out var val)
                ? PreviewExpressionEvaluator.FormatValue(val)
                : (p.DefaultExpression ?? string.Empty);

            results.Add(new PreviewPropDescriptor(
                Name: p.PropertyName,
                TypeName: p.TypeName,
                Category: "@param",
                EditorKind: kind,
                Value: currentStr,
                DefaultValue: p.DefaultExpression,
                IsReadOnly: false,
                IsModified: userOverrides.ContainsKey(p.PropertyName),
                EnumOptions: null,
                SourceLine: Math.Max(0, p.Span.StartLine)));
        }

        if (!string.IsNullOrWhiteSpace(doc.ScriptCode))
        {
            foreach (Match m in ScriptSignalRegex().Matches(doc.ScriptCode))
            {
                var innerType = m.Groups[1].Value.Trim();
                var sigName = m.Groups[2].Value.Trim();
                var initRaw = m.Groups[3].Value.Trim();
                if (seen.Contains(sigName) || !TryClassifyTypeSyntax(innerType, out var kind))
                {
                    continue;
                }

                seen.Add(sigName);
                var currentStr = scope.TryGet(sigName, out var val)
                    ? PreviewExpressionEvaluator.FormatValue(val)
                    : initRaw.Trim('"');

                results.Add(new PreviewPropDescriptor(
                    Name: sigName,
                    TypeName: innerType,
                    Category: "Signal",
                    EditorKind: kind,
                    Value: currentStr,
                    DefaultValue: initRaw,
                    IsReadOnly: false,
                    IsModified: userOverrides.ContainsKey(sigName),
                    EnumOptions: null,
                    SourceLine: 0));
            }
        }

        return results;
    }

    public static Dictionary<string, object?>? ConvertStringOverridesForScope(IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == 0) return null;
        var dict = new Dictionary<string, object?>(overrides.Count, StringComparer.Ordinal);
        foreach (var kv in overrides)
        {
            var raw = kv.Value;
            if (bool.TryParse(raw, out var b)) dict[kv.Key] = b;
            else if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv)) dict[kv.Key] = iv;
            else if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv)) dict[kv.Key] = dv;
            else dict[kv.Key] = raw;
        }
        return dict;
    }

    public static Dictionary<string, string> ReadAllSignalValues(WowComponent? instance)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (instance is null) return map;

        if (instance is IDevToolsInspectableComponent inspectable)
        {
            var list = new List<DevToolsComponentProperty>(12);
            try { inspectable.CollectDevToolsProperties(list); } catch { }
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (string.Equals(p.Category, "Signal", StringComparison.OrdinalIgnoreCase) && !p.IsReadOnly)
                {
                    map[p.Name] = p.Value ?? string.Empty;
                }
            }
        }

        var props = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        for (var i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            if (map.ContainsKey(prop.Name) || !prop.CanRead || prop.GetIndexParameters().Length != 0) continue;
            if (TryUnwrapWritableSignalType(prop.PropertyType, out var inner) && inner is not null &&
                TryClassifyClrType(inner, out _, out _, out _))
            {
                map[prop.Name] = ReadSignalValueAsString(instance, prop);
            }
        }

        return map;
    }

    public static Dictionary<string, (string CurrentValue, string? PreviousInitialDefault)> CaptureMutatedSignals(
        WowComponent? instance,
        IReadOnlyDictionary<string, string>? previousInitialDefaults)
    {
        var current = ReadAllSignalValues(instance);
        var mutated = new Dictionary<string, (string CurrentValue, string? PreviousInitialDefault)>(StringComparer.Ordinal);

        foreach (var kv in current)
        {
            string? prevInit = null;
            if (previousInitialDefaults is not null && previousInitialDefaults.TryGetValue(kv.Key, out var pi))
            {
                prevInit = pi;
                if (string.Equals(kv.Value, pi, StringComparison.Ordinal))
                {
                    continue;
                }
            }
            mutated[kv.Key] = (kv.Value, prevInit);
        }

        return mutated;
    }

    /// <summary>
    /// Applies a single property or <c>Signal&lt;T&gt;</c> mutation in-place on <paramref name="instance"/>.
    /// Returns <c>AppliedInPlace = true</c> when reactive notifications fired (no remount required), or
    /// <c>RequiresRemount = true</c> when the property is a mount-time auto/init parameter requiring a fast remount.
    /// </summary>
    public static (bool Succeeded, bool RequiresRemount, string? Error) TryMutateLiveMember(
        WowComponent instance,
        ReactiveScheduler scheduler,
        string name,
        string rawValue)
    {
        var beforeNotifs = scheduler.TotalNotifications;

        // 1. Check direct Signal<T> property/field first (always reactive in-place, never needs remount)
        if (TryMutateSignalMemberReflection(instance, name, rawValue))
        {
            return (Succeeded: true, RequiresRemount: false, Error: null);
        }

        // 2. Try zero-reflection IDevToolsInspectableComponent setter
        if (instance is IDevToolsInspectableComponent inspectable)
        {
            var list = new List<DevToolsComponentProperty>(12);
            var isSignalCategory = false;
            try
            {
                inspectable.CollectDevToolsProperties(list);
                for (var i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Name, name, StringComparison.Ordinal))
                    {
                        isSignalCategory = string.Equals(list[i].Category, "Signal", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                }
            }
            catch { }

            if (inspectable.TrySetDevToolsProperty(name, rawValue, out var err))
            {
                var firedReactive = isSignalCategory || scheduler.TotalNotifications != beforeNotifs;
                return (Succeeded: true, RequiresRemount: !firedReactive, Error: null);
            }

            // Fall through to reflection if property wasn't part of generated DevTools table (e.g. inherited base property)
            _ = err;
        }

        // 3. Reflection property setter
        var prop = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => p.CanWrite && p.GetIndexParameters().Length == 0 && string.Equals(p.Name, name, StringComparison.Ordinal));
        if (prop is not null && PreviewAssemblyLoader.TryConvertPropertyValue(rawValue, prop.PropertyType, out var converted))
        {
            try
            {
                prop.SetValue(instance, converted);
                var firedReactive = scheduler.TotalNotifications != beforeNotifs;
                return (Succeeded: true, RequiresRemount: !firedReactive, Error: null);
            }
            catch (Exception ex)
            {
                return (Succeeded: false, RequiresRemount: false, Error: ex.Message);
            }
        }

        return (Succeeded: false, RequiresRemount: true, Error: $"Property '{name}' could not be mutated in place.");
    }

    public static void RestoreMutatedSignals(
        WowComponent newInstance,
        IReadOnlyDictionary<string, string> newInitialDefaults,
        IReadOnlyDictionary<string, (string CurrentValue, string? PreviousInitialDefault)>? capturedMutated)
    {
        if (capturedMutated is null || capturedMutated.Count == 0) return;

        foreach (var kv in capturedMutated)
        {
            if (kv.Value.PreviousInitialDefault is not null &&
                newInitialDefaults.TryGetValue(kv.Key, out var newInit) &&
                !string.Equals(kv.Value.PreviousInitialDefault, newInit, StringComparison.Ordinal))
            {
                continue;
            }

            if (TryMutateSignalMemberReflection(newInstance, kv.Key, kv.Value.CurrentValue))
            {
                continue;
            }
            if (newInstance is IDevToolsInspectableComponent insp)
            {
                insp.TrySetDevToolsProperty(kv.Key, kv.Value.CurrentValue, out _);
            }
        }
    }

    public static void ApplyExplicitOverridesToSignals(
        WowComponent instance,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return;
        foreach (var kv in overrides)
        {
            if (TryMutateSignalMemberReflection(instance, kv.Key, kv.Value))
            {
                continue;
            }
            if (instance is IDevToolsInspectableComponent insp)
            {
                insp.TrySetDevToolsProperty(kv.Key, kv.Value, out _);
            }
        }
    }

    private static string? CleanLiteralString(string? rawExpr)
    {
        if (string.IsNullOrWhiteSpace(rawExpr)) return null;
        var t = rawExpr.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            return t[1..^1];
        }
        return t;
    }

    private static bool TryMutateSignalMemberReflection(WowComponent instance, string name, string rawValue)
    {
        var type = instance.GetType();
        object? sigObj = null;
        Type? sigType = null;

        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop is not null && prop.CanRead && prop.GetIndexParameters().Length == 0 &&
            TryUnwrapWritableSignalType(prop.PropertyType, out var pInner) && pInner is not null)
        {
            try { sigObj = prop.GetValue(instance); sigType = prop.PropertyType; } catch { }
        }

        if (sigObj is null)
        {
            var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field is not null && TryUnwrapWritableSignalType(field.FieldType, out var fInner) && fInner is not null)
            {
                try { sigObj = field.GetValue(instance); sigType = field.FieldType; } catch { }
            }
        }

        if (sigObj is null || sigType is null || !TryUnwrapWritableSignalType(sigType, out var innerType) || innerType is null)
        {
            return false;
        }

        if (!PreviewAssemblyLoader.TryConvertPropertyValue(rawValue, innerType, out var converted))
        {
            return false;
        }

        try
        {
            var valProp = sigObj.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            if (valProp is not null && valProp.CanWrite)
            {
                valProp.SetValue(sigObj, converted);
                return true;
            }
        }
        catch
        {
            // Ignore incompatible signal value writes.
        }

        return false;
    }

    private static bool TryUnwrapWritableSignalType(Type candidate, out Type? innerType)
    {
        innerType = null;
        if (!candidate.IsGenericType) return false;
        var def = candidate.GetGenericTypeDefinition();
        if (def == typeof(Signal<>))
        {
            innerType = candidate.GetGenericArguments()[0];
            return true;
        }
        return false;
    }

    private static string ReadSignalValueAsString(object owner, PropertyInfo signalProp)
    {
        try
        {
            var sig = signalProp.GetValue(owner);
            if (sig is null) return string.Empty;
            var peekMethod = sig.GetType().GetMethod("Peek", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            var raw = peekMethod is not null
                ? peekMethod.Invoke(sig, null)
                : sig.GetType().GetProperty("Value")?.GetValue(sig);
            var innerType = signalProp.PropertyType.GetGenericArguments()[0];
            return FormatClrValue(raw, innerType);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FormatClrValue(object? val, Type declaredType)
    {
        if (val is null) return string.Empty;
        if (val is ColorRgba c)
        {
            return c.A == 255
                ? $"#{c.R:X2}{c.G:X2}{c.B:X2}"
                : $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";
        }
        if (val is bool b) return b ? "true" : "false";
        if (val is float f) return f.ToString("0.##", CultureInfo.InvariantCulture);
        if (val is double d) return d.ToString("0.##", CultureInfo.InvariantCulture);
        if (val is IFormattable fmt && (declaredType.IsPrimitive || declaredType == typeof(decimal)))
        {
            return fmt.ToString(null, CultureInfo.InvariantCulture);
        }
        return val.ToString() ?? string.Empty;
    }

    private static bool TryClassifyClrType(Type rawType, out string editorKind, out string displayType, out string[]? enumOptions)
    {
        enumOptions = null;
        var isNullable = Nullable.GetUnderlyingType(rawType) is not null;
        var t = Nullable.GetUnderlyingType(rawType) ?? rawType;
        var suffix = isNullable ? "?" : string.Empty;

        if (t == typeof(string))
        {
            editorKind = "string";
            displayType = "string";
            return true;
        }
        if (t == typeof(bool))
        {
            editorKind = "bool";
            displayType = "bool" + suffix;
            return true;
        }
        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(uint))
        {
            editorKind = "int";
            displayType = (t == typeof(int) ? "int" : t.Name.ToLowerInvariant()) + suffix;
            return true;
        }
        if (t == typeof(float) || t == typeof(double) || t == typeof(decimal))
        {
            editorKind = "float";
            displayType = (t == typeof(float) ? "float" : t == typeof(double) ? "double" : "decimal") + suffix;
            return true;
        }
        if (t == typeof(ColorRgba))
        {
            editorKind = "color";
            displayType = "ColorRgba" + suffix;
            return true;
        }
        if (t.IsEnum)
        {
            editorKind = "enum";
            displayType = t.Name + suffix;
            enumOptions = Enum.GetNames(t);
            return enumOptions.Length > 0;
        }

        editorKind = "readonly";
        displayType = t.Name;
        return false;
    }

    private static bool TryClassifyTypeSyntax(string rawTypeSyntax, out string editorKind)
    {
        var t = rawTypeSyntax.Trim().TrimEnd('?');
        switch (t)
        {
            case "string" or "String":
                editorKind = "string";
                return true;
            case "bool" or "Boolean":
                editorKind = "bool";
                return true;
            case "int" or "Int32" or "long" or "Int64" or "short" or "byte" or "uint":
                editorKind = "int";
                return true;
            case "float" or "Single" or "double" or "Double" or "decimal" or "Decimal":
                editorKind = "float";
                return true;
            case "ColorRgba" or "WowUI.Style.ColorRgba":
                editorKind = "color";
                return true;
            default:
                editorKind = "readonly";
                return false;
        }
    }

    private static string MapEditorKind(DevToolsPropertyEditorKind kind) => kind switch
    {
        DevToolsPropertyEditorKind.String => "string",
        DevToolsPropertyEditorKind.Bool => "bool",
        DevToolsPropertyEditorKind.Integer => "int",
        DevToolsPropertyEditorKind.Float => "float",
        DevToolsPropertyEditorKind.Color => "color",
        DevToolsPropertyEditorKind.Enum => "enum",
        _ => "readonly"
    };
}
