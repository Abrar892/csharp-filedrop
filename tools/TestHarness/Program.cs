using System.Reflection;

// Runs every [Fact] in the test assembly by reflection and reports pass/fail.
// `dotnet test` hangs in sandboxed environments (the vstest host never
// connects), so this is the supported way to run the suite here:
//   dotnet run --project tools/TestHarness
var testAssembly = typeof(FileDrop.Tests.ChunkStoreTests).Assembly;
var passed = 0;
var failed = 0;
var failures = new List<string>();

foreach (var type in testAssembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract))
{
    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .Where(m => m.GetCustomAttributes().Any(a => a.GetType().FullName == "Xunit.FactAttribute"))
        .OrderBy(m => m.Name))
    {
        var label = $"{type.Name}.{method.Name}";
        try
        {
            var instance = Activator.CreateInstance(type)!;
            try
            {
                var result = method.Invoke(instance, null);
                if (result is Task task) await task;
            }
            finally
            {
                (instance as IDisposable)?.Dispose();
            }
            passed++;
            Console.WriteLine($"  PASS {label}");
        }
        catch (Exception ex)
        {
            failed++;
            var inner = ex is TargetInvocationException tie ? tie.InnerException ?? ex : ex;
            failures.Add($"{label}: {inner.GetType().Name}: {inner.Message}");
            Console.WriteLine($"  FAIL {label}: {inner.GetType().Name}: {inner.Message}");
        }
    }
}

Console.WriteLine($"\n{passed} passed, {failed} failed, {passed + failed} total.");
if (failures.Count > 0)
{
    Console.WriteLine("Failures:");
    failures.ForEach(f => Console.WriteLine(" - " + f));
}
return failed == 0 ? 0 : 1;
