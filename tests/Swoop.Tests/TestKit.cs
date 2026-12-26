// Tiny test runner (no NuGet). Add tests in any file:  [Test] public static void Name() { Check.Equal(1, 1); }
// Methods may return Task. Run: dotnet run --project tests/Swoop.Tests [name filter]
using System.Reflection;

namespace Swoop.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public static class Check
{
    public static void True(bool condition, string what = "expected true")
    {
        if (!condition) throw new Exception(what);
    }

    public static void Equal<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what} expected <{expected}> got <{actual}>");
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        int pass = 0, fail = 0;
        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<TestAttribute>() != null)
            .Where(m => args.Length == 0 || $"{m.DeclaringType!.Name}.{m.Name}".Contains(args[0], StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name);
        foreach (var test in tests)
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(null);   // a test that made a control leaves one nobody pumps
                if (test.Invoke(null, null) is Task t) await t.WaitAsync(TimeSpan.FromSeconds(60));
                pass++;
            }
            catch (Exception e)
            {
                fail++;
                Console.WriteLine($"FAIL {test.DeclaringType!.Name}.{test.Name}: {(e is TargetInvocationException { InnerException: { } i } ? i : e).Message}");
            }
        }
        Console.WriteLine($"{pass} passed, {fail} failed");
        return fail == 0 ? 0 : 1;
    }
}
