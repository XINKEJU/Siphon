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
