using System.Reflection;

namespace Siphon.Core.Tests;

/// <summary>标记一个零依赖测试方法（无参、公开或非公开实例/静态均可）。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FactAttribute : Attribute;

/// <summary>最小断言集合；失败抛 AssertionException，由运行器捕获计数。</summary>
public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
        {
            throw new AssertionException(message ?? "期望 true，实际 false");
        }
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
        {
            throw new AssertionException(message ?? "期望 false，实际 true");
        }
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (expected is null && actual is null)
        {
            return;
        }

        if (expected is byte[] eBytes && actual is byte[] aBytes)
        {
            EqualBytes(eBytes, aBytes, message);
            return;
        }

        if (!Equals(expected, actual))
        {
            throw new AssertionException(message ?? $"期望 {Format(expected)}，实际 {Format(actual)}");
        }
    }

    /// <summary>集合按序相等（自定义 runner 无 xUnit 的深度集合比较，这里补齐）。</summary>
    public static void Equal<T>(IEnumerable<T> expected, IEnumerable<T> actual, string? message = null)
    {
        var e = expected as IReadOnlyList<T> ?? expected.ToList();
        var a = actual as IReadOnlyList<T> ?? actual.ToList();
        if (e.Count != a.Count || !e.SequenceEqual(a))
        {
            throw new AssertionException(message ??
                $"期望 [{string.Join(", ", e.Select(i => Format(i)))}]，实际 [{string.Join(", ", a.Select(i => Format(i)))}]");
        }
    }

    public static void EqualBytes(byte[] expected, byte[] actual, string? message = null)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
        {
            throw new AssertionException(
                message ?? $"字节不匹配：期望 {Convert.ToHexString(expected)}，实际 {Convert.ToHexString(actual)}");
        }
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
        {
            throw new AssertionException(message ?? $"期望 null，实际 {Format(value)}");
        }
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
        {
            throw new AssertionException(message ?? "期望非 null，实际 null");
        }
    }

    public static void Contains(string expectedSubstring, string actual)
    {
        if (!actual.Contains(expectedSubstring, StringComparison.Ordinal))
        {
            throw new AssertionException($"期望包含 \"{expectedSubstring}\"，实际 \"{actual}\"");
        }
    }

    public static void Contains<T>(T expected, IEnumerable<T> items, string? message = null)
    {
        if (!items.Contains(expected))
        {
            throw new AssertionException(
                message ?? $"期望集合包含 {Format(expected)}，实际 [{string.Join(", ", items.Select(i => Format(i)))}]");
        }
    }

    public static void DoesNotContain(string unexpectedSubstring, string actual, string? message = null)
    {
        if (actual.Contains(unexpectedSubstring, StringComparison.Ordinal))
        {
            throw new AssertionException(
                message ?? $"期望不包含 \"{unexpectedSubstring}\"，实际 \"{actual}\"");
        }
    }

    public static void DoesNotContain<T>(T unexpected, IEnumerable<T> items, string? message = null)
    {
        if (items.Contains(unexpected))
        {
            throw new AssertionException(
                message ?? $"期望集合不包含 {Format(unexpected)}，实际 [{string.Join(", ", items.Select(i => Format(i)))}]");
        }
    }

    public static void StartsWith(string prefix, string actual, string? message = null)
    {
        if (!actual.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new AssertionException(message ?? $"期望以 \"{prefix}\" 开头，实际 \"{actual}\"");
        }
    }

    public static void Empty<T>(IEnumerable<T> items, string? message = null)
    {
        var list = items.ToList();
        if (list.Count != 0)
        {
            throw new AssertionException(
                message ?? $"期望空集合，实际 {list.Count} 项：[{string.Join(", ", list.Take(5).Select(i => Format(i)))}]");
        }
    }

    public static void Single<T>(IEnumerable<T> items, string? message = null)
        => Equal(1, items.Count(), message ?? "期望集合恰好 1 项");

    public static T Single<T>(IEnumerable<T> items, Func<T, bool> predicate)
    {
        var matches = items.Where(predicate).ToList();
        Equal(1, matches.Count, $"期望恰好 1 项命中谓词，实际 {matches.Count}");
        return matches[0];
    }

    public static void All<T>(IEnumerable<T> items, Action<T> check)
    {
        foreach (var item in items)
        {
            check(item);
        }
    }

    public static void NotEqual<T>(T expected, T actual, string? message = null)
    {
        if (Equals(expected, actual))
        {
            throw new AssertionException(message ?? $"期望不等于 {Format(expected)}，实际相等");
        }
    }

    public static T Throws<T>(Action action, string? message = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException(
                message ?? $"期望抛出 {typeof(T).Name}，实际抛出 {ex.GetType().Name}: {ex.Message}");
        }

        throw new AssertionException(message ?? $"期望抛出 {typeof(T).Name}，实际没有抛出");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> action, string? message = null) where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException(
                message ?? $"期望抛出 {typeof(T).Name}，实际抛出 {ex.GetType().Name}: {ex.Message}");
        }

        throw new AssertionException(message ?? $"期望抛出 {typeof(T).Name}，实际没有抛出");
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        byte[] bytes => Convert.ToHexString(bytes),
        _ => value.ToString() ?? value.GetType().Name
    };
}

public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}
