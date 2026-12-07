using System.Reflection;
using System.Runtime.CompilerServices;
using StreamProfiling.Core;

namespace StreamProfiling.Tests;

public sealed class PerformanceInvariantTests
{
    [Fact]
    public void LineRecord_is_a_readonly_value_type()
    {
        Type type = typeof(LineRecord);

        Assert.True(type.IsValueType, "LineRecord must remain a struct to avoid heap allocations.");
        Assert.True(
            type.IsDefined(typeof(IsReadOnlyAttribute), inherit: false),
            "LineRecord must remain readonly to prevent defensive struct copies.");
    }

    [Fact]
    public void Core_assembly_has_no_cli_or_benchmark_dependencies()
    {
        AssemblyName[] referenced = typeof(ExternalMergeSorter).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(referenced, r => string.Equals(r.Name, "BenchmarkDotNet", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, r => string.Equals(r.Name, "System.CommandLine", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Core_assembly_does_not_reference_console_api()
    {
        AssemblyName[] referenced = typeof(ExternalMergeSorter).Assembly.GetReferencedAssemblies();

        Assert.DoesNotContain(referenced, r => string.Equals(r.Name, "System.Console", StringComparison.OrdinalIgnoreCase));
    }
}
