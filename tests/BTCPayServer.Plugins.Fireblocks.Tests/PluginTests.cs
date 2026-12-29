using BTCPayServer.Abstractions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BTCPayServer.Plugins.Fireblocks.Tests;

public class PluginTests
{
    [Fact]
    public void AssemblyExposesOneDiscoverablePluginWithMetadata()
    {
        var type = Assert.Single(typeof(Plugin).Assembly.GetExportedTypes(),
            t => !t.IsAbstract && typeof(IBTCPayServerPlugin).IsAssignableFrom(t));
        var plugin = Assert.IsType<Plugin>(Activator.CreateInstance(type));

        Assert.Equal("BTCPayServer.Plugins.Fireblocks", plugin.Identifier);
        Assert.Equal(typeof(Plugin).Assembly.GetName().Name, plugin.Identifier);
        Assert.Equal("BTCPay Server Fireblocks", plugin.Name);
        Assert.Equal(new Version(0, 1, 8), plugin.Version);
        Assert.Contains("hosted payment links", plugin.Description);
        var dependency = Assert.Single(plugin.Dependencies);
        Assert.Equal("BTCPayServer", dependency.Identifier);
        Assert.Equal(">=2.5.0 && <2.6.0", dependency.Condition);
    }

    [Theory]
    [InlineData("2.4.6", false)]
    [InlineData("2.4.7", false)]
    [InlineData("2.4.99", false)]
    [InlineData("2.5.0", true)]
    [InlineData("2.5.0.0", true)]
    [InlineData("2.5.1", true)]
    [InlineData("2.5.99", true)]
    [InlineData("2.6.0", false)]
    [InlineData("2.6.0.0", false)]
    [InlineData("3.0.0", false)]
    public void DependencyEnforcesSupportedHostVersions(string version, bool supported)
    {
        var dependency = Assert.Single(new Plugin().Dependencies);
        Assert.True(VersionCondition.TryParse(dependency.Condition, out _));
        Assert.Equal(supported, dependency.ParseCondition().IsFulfilled(Version.Parse(version)));
    }

    [Fact]
    public void ExecuteRegistersRealPaymentHandlerAndCheckoutExtension()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new object());

        new Plugin().Execute(services);

        Assert.Contains(services, d => d.ServiceType == typeof(object));
        Assert.Single(services, d => d.ServiceType == typeof(BTCPayServer.Payments.IPaymentMethodHandler) &&
            d.ImplementationType == typeof(BTCPayServer.Plugins.Fireblocks.Payments.FireblocksPaymentMethodHandler));
        Assert.Single(services, d => d.ServiceType == typeof(BTCPayServer.Payments.ICheckoutModelExtension) &&
            d.ImplementationType == typeof(BTCPayServer.Plugins.Fireblocks.Payments.FireblocksCheckoutModelExtension));
        Assert.Single(services, d => d.ServiceType == typeof(BTCPayServer.Plugins.Webhooks.WebhookTriggerProvider));
        var webhook = Assert.Single(services, d => d.ServiceType == typeof(BTCPayServer.Plugins.Webhooks.Views.AvailableWebhookViewModel));
        Assert.Equal(Flow.FlowReceiptWebhookEvent.EventType,
            Assert.IsType<BTCPayServer.Plugins.Webhooks.Views.AvailableWebhookViewModel>(webhook.ImplementationInstance).Type);
        Assert.Contains(services, d => d.ServiceType == typeof(Flow.FlowReceiptNotificationDispatcher));
        Assert.Same(services, services.AddFireblocksPaymentMethod());
    }
}
