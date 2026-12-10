using System.Reflection;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ScaffoldSmokeTests
{
    [Fact]
    public void CoreAndOcrAssembliesCanBeLoaded()
    {
        foreach (string name in new[] { "OwTranslator.Core", "OwTranslator.Ocr" })
        {
            var assembly = Assembly.Load(name);
            Assert.Equal(name, assembly.GetName().Name);
        }
    }
}
