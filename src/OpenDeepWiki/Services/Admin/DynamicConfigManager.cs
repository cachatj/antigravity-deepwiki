using Microsoft.Extensions.Options;
using OpenDeepWiki.Services.Wiki;

namespace OpenDeepWiki.Services.Admin;

/// <summary>
/// Dynamic configuration manager used to update configuration from system settings
/// </summary>
public interface IDynamicConfigManager
{
    /// <summary>
    /// Refresh WikiGeneratorOptions configuration
    /// </summary>
    Task RefreshWikiGeneratorOptionsAsync();
}

/// <summary>
/// Dynamic configuration manager implementation
/// </summary>
public class DynamicConfigManager : IDynamicConfigManager
{
    private readonly IOptionsMonitor<WikiGeneratorOptions> _optionsMonitor;
    private readonly IOptions<WikiGeneratorOptions>? _options;
    private readonly IAdminSettingsService _settingsService;
    private readonly ILogger<DynamicConfigManager> _logger;

    public DynamicConfigManager(
        IOptionsMonitor<WikiGeneratorOptions> optionsMonitor,
        IAdminSettingsService settingsService,
        ILogger<DynamicConfigManager> logger,
        IOptions<WikiGeneratorOptions>? options = null)
    {
        _optionsMonitor = optionsMonitor;
        _options = options;
        _settingsService = settingsService;
        _logger = logger;
    }

    /// <summary>
    /// Refresh WikiGeneratorOptions configuration
    /// </summary>
    public async Task RefreshWikiGeneratorOptionsAsync()
    {
        try
        {
            var targets = new List<WikiGeneratorOptions> { _optionsMonitor.CurrentValue };
            if (_options?.Value != null && !ReferenceEquals(_options.Value, _optionsMonitor.CurrentValue))
            {
                targets.Add(_options.Value);
            }

            // Get all AI-related system settings
            var aiSettings = await _settingsService.GetSettingsAsync("ai");

            // Apply settings to every cached WikiGeneratorOptions instance (IOptionsMonitor and IOptions)
            foreach (var target in targets)
            {
                foreach (var setting in aiSettings)
                {
                    SystemSettingDefaults.ApplySettingToOption(target, setting.Key, setting.Value ?? string.Empty);
                }
            }

            var effective = _optionsMonitor.CurrentValue;
            _logger.LogInformation(
                "WikiGeneratorOptions configuration refreshed from system settings. CatalogRequestType: {CatalogRequestType}, CatalogModel: {CatalogModel}, CatalogEndpoint: {CatalogEndpoint}, ContentRequestType: {ContentRequestType}, ContentModel: {ContentModel}, ContentEndpoint: {ContentEndpoint}",
                effective.CatalogRequestType,
                effective.CatalogModel,
                effective.CatalogEndpoint,
                effective.ContentRequestType,
                effective.ContentModel,
                effective.ContentEndpoint);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh WikiGeneratorOptions configuration");
            throw;
        }
    }
}
