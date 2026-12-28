using System.Reflection;

namespace Siphon.Core.Tests;

public static class Program
{
    public static int Main()
    {
        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.GetCustomAttribute<FactAttribute>() is not null)
                .Select(m => (Type: t, Method: m)))
            .OrderBy(x => x.Type.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Method.Name, StringComparer.Ordinal)
            .ToList();

        var passed = 0;
        var failures = new List<string>();
        foreach (var (type, method) in tests)
        {
            object? instance = method.IsStatic ? null : Activator.CreateInstance(type);
            try
            {
                method.Invoke(instance, null);
                passed++;
                Console.WriteLine($"PASS {type.Name}.{method.Name}");
            }
            catch (Exception ex)
            {
                var reason = ex is TargetInvocationException tie ? tie.InnerException : ex;
                failures.Add($"{type.Name}.{method.Name}: {reason?.Message}");
                Console.WriteLine($"FAIL {type.Name}.{method.Name}: {reason?.Message}");
                Console.WriteLine(reason?.StackTrace);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{passed}/{tests.Count} passed, {failures.Count} failed");
        return failures.Count == 0 ? 0 : 1;
    }
}
