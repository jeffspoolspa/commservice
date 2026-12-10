using System.Reflection;

namespace Architecture.Tests;

/// <summary>Dependencies point one way: Service → Providers, Ledger → Application → Domain → SharedKernel. Providers (the only
/// code that knows Resend and RingCentral) and Ledger (the only code that knows the database) never reference each other.</summary>
public class LayerTests
{
    private static readonly string[] Ours = ["SharedKernel", "Domain", "Application", "Providers", "Ledger", "Service"];

    private static string[] References(string assembly) =>
        [.. Assembly.Load(assembly).GetReferencedAssemblies().Select(a => a.Name!).Where(Ours.Contains).Order()];

    [Theory]
    [InlineData("Domain", new[] { "SharedKernel" })]
    [InlineData("Application", new[] { "Domain", "SharedKernel" })]
    [InlineData("Providers", new[] { "Application", "Domain", "SharedKernel" })]
    [InlineData("Ledger", new[] { "Application", "Domain", "SharedKernel" })]
    public void Each_layer_references_only_what_it_may(string assembly, string[] allowed) =>
        Assert.All(References(assembly), r => Assert.Contains(r, allowed));

    [Fact]
    public void Providers_and_Ledger_never_reference_each_other()
    {
        Assert.DoesNotContain("Ledger", References("Providers"));
        Assert.DoesNotContain("Providers", References("Ledger"));
    }
}
