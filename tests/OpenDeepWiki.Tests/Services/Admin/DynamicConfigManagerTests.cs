using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenDeepWiki.Agents;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Models.Admin;
using OpenDeepWiki.Services.Admin;
using OpenDeepWiki.Services.Wiki;
using OpenDeepWiki.Tests.Chat.Config;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Admin;

public class DynamicConfigManagerTests
{
    private static TestConfigDbContext CreateInMemoryContext()
    {
        var dbOptions = new DbContextOptionsBuilder<TestConfigDbContext>()
            .UseInMemoryDatabase($"dynamic-config-test-{Guid.NewGuid()}")
            .Options;

        return new TestConfigDbContext(dbOptions);
    }

    private static ServiceProvider BuildServiceProvider(TestConfigDbContext dbContext)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<WikiGeneratorOptions>()
            .Configure(options =>
            {
                options.CatalogRequestType = AiRequestType.Gemini;
                options.CatalogModel = "gemini-4-neon";
                options.CatalogEndpoint = null;
                options.CatalogApiKey = "google-key";
                options.ContentRequestType = AiRequestType.Gemini;
                options.ContentModel = "gemini-4-neon";
                options.ContentEndpoint = null;
                options.ContentApiKey = "google-key";
            });

        services.AddSingleton(dbContext);
        services.AddScoped<IAdminSettingsService>(_ => new AdminSettingsService(dbContext));
        services.AddScoped<IDynamicConfigManager>(sp => new DynamicConfigManager(
            sp.GetRequiredService<IOptionsMonitor<WikiGeneratorOptions>>(),
            sp.GetRequiredService<IAdminSettingsService>(),
            NullLogger<DynamicConfigManager>.Instance,
            sp.GetRequiredService<IOptions<WikiGeneratorOptions>>()));

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task RefreshWikiGeneratorOptionsAsync_UpdatesBothOptionsMonitorAndOptionsInstances()
    {
        await using var context = CreateInMemoryContext();
        context.SystemSettings.AddRange(
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CATALOG_REQUEST_TYPE", Value = "LMStudio", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CATALOG_ENDPOINT", Value = " http://192.168.194.164:1234/v1 ", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CATALOG_MODEL", Value = " wizardcoder-33b-v1.1 ", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CATALOG_API_KEY", Value = "", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CONTENT_REQUEST_TYPE", Value = "LMStudio", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CONTENT_ENDPOINT", Value = "http://192.168.194.164:1234/v1", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CONTENT_MODEL", Value = "wizardcoder-33b-v1.1", Category = "ai" },
            new SystemSetting { Id = Guid.NewGuid().ToString(), Key = "WIKI_CONTENT_API_KEY", Value = "", Category = "ai" }
        );
        await context.SaveChangesAsync();

        await using var provider = BuildServiceProvider(context);
        var monitor = provider.GetRequiredService<IOptionsMonitor<WikiGeneratorOptions>>();
        var snapshotOptions = provider.GetRequiredService<IOptions<WikiGeneratorOptions>>();

        // Confirm DI caches distinct instances for IOptionsMonitor vs IOptions
        Assert.False(ReferenceEquals(monitor.CurrentValue, snapshotOptions.Value));
        Assert.Equal("gemini-4-neon", monitor.CurrentValue.CatalogModel);
        Assert.Equal("gemini-4-neon", snapshotOptions.Value.ContentModel);

        using var scope = provider.CreateScope();
        var configManager = scope.ServiceProvider.GetRequiredService<IDynamicConfigManager>();
        await configManager.RefreshWikiGeneratorOptionsAsync();

        foreach (var target in new[] { monitor.CurrentValue, snapshotOptions.Value })
        {
            Assert.Equal(AiRequestType.LMStudio, target.CatalogRequestType);
            Assert.Equal("http://192.168.194.164:1234/v1", target.CatalogEndpoint);
            Assert.Equal("wizardcoder-33b-v1.1", target.CatalogModel);
            Assert.Equal(string.Empty, target.CatalogApiKey);

            Assert.Equal(AiRequestType.LMStudio, target.ContentRequestType);
            Assert.Equal("http://192.168.194.164:1234/v1", target.ContentEndpoint);
            Assert.Equal("wizardcoder-33b-v1.1", target.ContentModel);
            Assert.Equal(string.Empty, target.ContentApiKey);
        }
    }

    [Fact]
    public async Task AdminSettingsService_UpdateSettingsAsync_AssignsAiCategoryForNewWikiSettings()
    {
        await using var context = CreateInMemoryContext();
        await using var provider = BuildServiceProvider(context);

        using var scope = provider.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
        var configManager = scope.ServiceProvider.GetRequiredService<IDynamicConfigManager>();

        await settingsService.UpdateSettingsAsync(
        [
            new UpdateSettingRequest { Key = "WIKI_CONTENT_REQUEST_TYPE", Value = "LMStudio" },
            new UpdateSettingRequest { Key = "WIKI_CONTENT_MODEL", Value = "wizardcoder-33b-v1.1" }
        ]);

        var savedModel = await context.SystemSettings.FirstAsync(s => s.Key == "WIKI_CONTENT_MODEL");
        var savedType = await context.SystemSettings.FirstAsync(s => s.Key == "WIKI_CONTENT_REQUEST_TYPE");
        Assert.Equal("ai", savedModel.Category);
        Assert.Equal("ai", savedType.Category);

        await configManager.RefreshWikiGeneratorOptionsAsync();

        var monitor = provider.GetRequiredService<IOptionsMonitor<WikiGeneratorOptions>>();
        Assert.Equal(AiRequestType.LMStudio, monitor.CurrentValue.ContentRequestType);
        Assert.Equal("wizardcoder-33b-v1.1", monitor.CurrentValue.ContentModel);
    }
}
