using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace WowUI.PreviewHost;

/// <summary>
/// Representative design-time enum used to close generic components constrained with <c>where TEnum : struct, Enum</c>
/// (for example <c>ArcEnumSelector&lt;TEnum&gt;</c>) so three realistic options render out of the box.
/// </summary>
public enum PreviewSampleOption
{
    /// <summary>Primary overview option.</summary>
    Overview = 0,

    /// <summary>Secondary analytics option.</summary>
    Analytics = 1,

    /// <summary>Tertiary settings option.</summary>
    Settings = 2
}

/// <summary>
/// Representative design-time row/item model used when closing unconstrained or <c>new()</c>-constrained generic data controls.
/// </summary>
public sealed class PreviewSampleRecord
{
    /// <summary>Unique sample key.</summary>
    public string Id { get; set; } = "item-1";

    /// <summary>Primary display label.</summary>
    public string Name { get; set; } = "Sample Item";

    /// <summary>Secondary status text.</summary>
    public string Status { get; set; } = "Active";

    /// <summary>Sample numeric metric.</summary>
    public double Value { get; set; } = 64.0;

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>
/// Safe <see cref="DispatchProxy"/> fallback for public interfaces loaded in non-collectible contexts when no concrete
/// design-time implementation exists, returning non-null default values, completed tasks, and empty collections.
/// </summary>
public class PreviewInterfaceDispatchProxy : DispatchProxy
{
    private Type? _interfaceType;
    private Func<Type, object?>? _valueSynthesizer;
    private readonly ConcurrentDictionary<MethodInfo, object?> _cachedReturnValues = new();

    internal void Configure(Type interfaceType, Func<Type, object?> valueSynthesizer)
    {
        _interfaceType = interfaceType;
        _valueSynthesizer = valueSynthesizer;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        if (targetMethod.DeclaringType == typeof(object))
        {
            return targetMethod.Name switch
            {
                nameof(ToString) => $"DesignTime<{_interfaceType?.Name ?? "Service"}>",
                nameof(GetHashCode) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this),
                nameof(Equals) => ReferenceEquals(this, args is { Length: > 0 } ? args[0] : null),
                _ => null
            };
        }

        var retType = targetMethod.ReturnType;
        if (retType == typeof(void))
        {
            return null;
        }

        if (retType == typeof(Task))
        {
            return Task.CompletedTask;
        }

        if (retType == typeof(ValueTask))
        {
            return ValueTask.CompletedTask;
        }

        return _cachedReturnValues.GetOrAdd(targetMethod, m => BuildReturnValue(m.ReturnType));
    }

    private object? BuildReturnValue(Type retType)
    {
        if (retType.IsGenericType)
        {
            var def = retType.GetGenericTypeDefinition();
            if (def == typeof(Task<>))
            {
                var innerType = retType.GetGenericArguments()[0];
                var innerVal = SynthesizeSafe(innerType);
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))?.MakeGenericMethod(innerType);
                return fromResult?.Invoke(null, [innerVal]);
            }

            if (def == typeof(ValueTask<>))
            {
                var innerType = retType.GetGenericArguments()[0];
                var innerVal = SynthesizeSafe(innerType);
                return Activator.CreateInstance(retType, innerVal);
            }
        }

        return SynthesizeSafe(retType);
    }

    private object? SynthesizeSafe(Type type)
    {
        if (_valueSynthesizer is not null)
        {
            try
            {
                var v = _valueSynthesizer(type);
                if (v is not null)
                {
                    return v;
                }
            }
            catch
            {
                // Fall through to primitive fallbacks.
            }
        }

        if (type == typeof(string))
        {
            return string.Empty;
        }

        if (type.IsValueType)
        {
            try
            {
                return Activator.CreateInstance(type);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    internal static bool TryCreate(Type interfaceType, Func<Type, object?> valueSynthesizer, out object? proxy)
    {
        proxy = null;
        if (!interfaceType.IsInterface || !interfaceType.IsVisible || interfaceType.ContainsGenericParameters)
        {
            return false;
        }

        try
        {
            var createMethod = typeof(DispatchProxy)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(static m => m.Name == nameof(Create) && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2);
            if (createMethod is null)
            {
                return false;
            }

            var closed = createMethod.MakeGenericMethod(interfaceType, typeof(PreviewInterfaceDispatchProxy));
            var instance = closed.Invoke(null, null);
            if (instance is PreviewInterfaceDispatchProxy typed)
            {
                typed.Configure(interfaceType, valueSynthesizer);
                proxy = instance;
                return true;
            }
        }
        catch
        {
            // Collectible ALC interfaces cannot be implemented by default-ALC DispatchProxy; caller falls back cleanly.
        }

        return false;
    }
}

/// <summary>
/// Compiles and caches typed design-time delegates (<c>Func&lt;...&gt;</c>, <c>Action&lt;...&gt;</c>, <c>Predicate&lt;T&gt;</c>,
/// <c>KeySelector</c>, <c>TextSelector</c>) so components with required delegate properties mount without throwing.
/// </summary>
internal static class PreviewDelegateFactory
{
    private static readonly ConcurrentDictionary<(Type DelegateType, string Hint), Delegate?> Cache = new();
    private static readonly MethodInfo FormatItemMethod =
        typeof(PreviewDelegateFactory).GetMethod(nameof(FormatItemAsString), BindingFlags.NonPublic | BindingFlags.Static)!;

    public static bool TryCreate(Type delegateType, string? memberHint, Func<Type, object?> valueSynthesizer, out Delegate? result)
    {
        result = null;
        if (!typeof(Delegate).IsAssignableFrom(delegateType) ||
            delegateType == typeof(Delegate) ||
            delegateType == typeof(MulticastDelegate) ||
            delegateType.ContainsGenericParameters)
        {
            return false;
        }

        var normalizedHint = NormalizeHint(memberHint);
        result = Cache.GetOrAdd((delegateType, normalizedHint), key => CompileDelegate(key.DelegateType, key.Hint, valueSynthesizer));
        return result is not null;
    }

    private static string NormalizeHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return string.Empty;
        if (hint.Contains("Key", StringComparison.OrdinalIgnoreCase)) return "key";
        if (hint.Contains("Filter", StringComparison.OrdinalIgnoreCase) || hint.Contains("Predicate", StringComparison.OrdinalIgnoreCase)) return "filter";
        return "default";
    }

    private static Delegate? CompileDelegate(Type delegateType, string hint, Func<Type, object?> valueSynthesizer)
    {
        try
        {
            var invoke = delegateType.GetMethod("Invoke");
            if (invoke is null) return null;

            var pars = invoke.GetParameters();
            var paramExprs = new ParameterExpression[pars.Length];
            for (var i = 0; i < pars.Length; i++)
            {
                paramExprs[i] = Expression.Parameter(pars[i].ParameterType, $"p{i}");
            }

            var retType = invoke.ReturnType;
            Expression body;
            if (retType == typeof(void))
            {
                body = Expression.Empty();
            }
            else if (retType == typeof(Task))
            {
                body = Expression.Constant(Task.CompletedTask, typeof(Task));
            }
            else if (retType == typeof(ValueTask))
            {
                body = Expression.Constant(ValueTask.CompletedTask, typeof(ValueTask));
            }
            else if (pars.Length >= 1 && !pars[0].ParameterType.IsByRef && retType.IsAssignableFrom(pars[0].ParameterType))
            {
                // Identity selector (e.g., Func<TRow, TRow> KeySelector)
                body = paramExprs[0].Type == retType
                    ? paramExprs[0]
                    : Expression.Convert(paramExprs[0], retType);
            }
            else if (pars.Length >= 1 && !pars[0].ParameterType.IsByRef && retType == typeof(string))
            {
                var boxed = pars[0].ParameterType.IsValueType
                    ? Expression.Convert(paramExprs[0], typeof(object))
                    : (Expression)paramExprs[0];
                body = Expression.Call(FormatItemMethod, boxed, Expression.Constant(hint));
            }
            else if (retType == typeof(bool))
            {
                body = Expression.Constant(true);
            }
            else if (retType == typeof(int) && hint == "key" && pars.Length >= 1 && !pars[0].ParameterType.IsByRef)
            {
                var boxed = pars[0].ParameterType.IsValueType
                    ? Expression.Convert(paramExprs[0], typeof(object))
                    : (Expression)paramExprs[0];
                var getHash = typeof(System.Runtime.CompilerServices.RuntimeHelpers).GetMethod(
                    nameof(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode),
                    [typeof(object)])!;
                body = Expression.Call(getHash, boxed);
            }
            else
            {
                object? fallback = null;
                try { fallback = valueSynthesizer(retType); } catch { }
                body = fallback is not null && retType.IsInstanceOfType(fallback)
                    ? Expression.Constant(fallback, retType)
                    : Expression.Default(retType);
            }

            // Cannot compile lambdas with ref/out parameters cleanly via simple Default body if out requires assignment; guard byref
            for (var i = 0; i < pars.Length; i++)
            {
                if (pars[i].ParameterType.IsByRef)
                {
                    return null;
                }
            }

            return Expression.Lambda(delegateType, body, paramExprs).Compile();
        }
        catch
        {
            return null;
        }
    }

    private static string FormatItemAsString(object? item, string hint)
    {
        if (item is null)
        {
            return hint == "key" ? "null-key" : string.Empty;
        }

        if (item is string s)
        {
            return s;
        }

        if (item is IFormattable fmt)
        {
            return fmt.ToString(null, CultureInfo.InvariantCulture);
        }

        return item.ToString() ?? "Sample";
    }
}
