#if NETSTANDARD2_0
namespace System.Runtime.CompilerServices;

/// <summary>
/// Minimal <c>netstandard2.0</c> array range-slicing helper required by Roslyn when lowering <c>T[][a..b]</c>.
/// </summary>
internal static class RuntimeHelpers
{
    public static T[] GetSubArray<T>(T[] array, Range range)
    {
        if (array is null)
        {
            throw new ArgumentNullException(nameof(array));
        }

        var (offset, length) = range.GetOffsetAndLength(array.Length);
        if (length == 0)
        {
            return Array.Empty<T>();
        }

        var dest = new T[length];
        Array.Copy(array, offset, dest, 0, length);
        return dest;
    }
}
#endif
