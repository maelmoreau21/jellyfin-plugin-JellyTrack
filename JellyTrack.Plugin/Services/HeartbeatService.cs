using System.Reflection;
using JellyTrack.Plugin.Models;
using System.Globalization;
using System.Linq;
using JellyTrack.Plugin.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace JellyTrack.Plugin.Services;

public class HeartbeatService : IScheduledTask, IHostedService, IDisposable
{
    private readonly JellyTrackApiClient _apiClient;
    private readonly IUserManager _userManager;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<HeartbeatService> _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private CancellationTokenSource? _backgroundCts;
    private Task? _backgroundLoop;

    public HeartbeatService(
        JellyTrackApiClient apiClient,
        IUserManager userManager,
        IServerApplicationHost appHost,
        ILogger<HeartbeatService> logger)
    {
        _apiClient = apiClient;
        _userManager = userManager;
        _appHost = appHost;
        _logger = logger;
    }

    public string Name => PluginLocalization.Translate("task.heartbeat.name", PluginLocalization.GetConfiguredLanguage());

    public string Key => "JellyTrackHeartbeat";

    public string Description => PluginLocalization.Translate("task.heartbeat.description", PluginLocalization.GetConfiguredLanguage());

    public string Category => "JellyTrack";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await SendHeartbeatInternalAsync("scheduler", cancellationToken).ConfigureAwait(false);
        progress.Report(100);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_backgroundLoop is not null)
        {
            return Task.CompletedTask;
        }

        MigrateLegacyHeartbeatIntervalIfNeeded();

        _backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _backgroundLoop = RunBackgroundLoopAsync(_backgroundCts.Token);
        var loadedVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        _logger.LogInformation("JellyTrack heartbeat background service started (plugin assembly v{Version})", loadedVersion);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_backgroundCts is null || _backgroundLoop is null)
        {
            return;
        }

        try
        {
            _backgroundCts.Cancel();
            await _backgroundLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
        finally
        {
            _backgroundCts.Dispose();
            _backgroundCts = null;
            _backgroundLoop = null;
            _logger.LogInformation("JellyTrack heartbeat background service stopped");
        }
    }

    private async Task RunBackgroundLoopAsync(CancellationToken cancellationToken)
    {
        // First heartbeat is sent immediately on startup to mark plugin online quickly.
        await SendHeartbeatInternalAsync("background-startup", cancellationToken).ConfigureAwait(false);

        while (!cancellationToken.IsCancellationRequested)
        {
            var intervalSeconds = GetHeartbeatIntervalSeconds();

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await SendHeartbeatInternalAsync("background-interval", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendHeartbeatInternalAsync(string source, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled)
        {
            return;
        }

        if (!IsConfigurationReadyForSend(config, out var skipReason))
        {
            _logger.LogWarning("Skipping JellyTrack heartbeat ({Source}): {Reason}", source, skipReason);
            return;
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LogContainerLocalhostHint(config.JellyTrackUrl);
            var payload = BuildHeartbeat(_apiClient, _appHost, UserSnapshotResolver.ResolveHeartbeatUsers(_userManager, _logger));

            var success = await _apiClient.SendEventAsync(payload, cancellationToken).ConfigureAwait(false);
            if (success)
            {
                _logger.LogInformation(
                    "JellyTrack heartbeat queued ({Source}) with {UserCount} users",
                    source,
                    payload.Users.Count);
            }
            else
            {
                _logger.LogWarning(
                    "JellyTrack heartbeat could not be queued ({Source}). Verify URL/API key/network reachability from Jellyfin host.",
                    source);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    internal static HeartbeatEvent BuildHeartbeat(JellyTrackApiClient apiClient, IServerApplicationHost appHost, List<HeartbeatUser> users)
    {
        var config = Plugin.Instance?.Configuration;
        var metrics = apiClient.GetRuntimeMetricsSnapshot();
        return new HeartbeatEvent
        {
            PluginVersion = Plugin.Instance?.Version.ToString() ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0",
            ServerId = appHost.SystemId,
            ServerName = appHost.FriendlyName,
            JellyfinVersion = appHost.ApplicationVersionString,
            Users = users,
            ServerLanguage = !string.IsNullOrWhiteSpace(config?.PreferredLanguage)
                ? config.PreferredLanguage
                : CultureInfo.CurrentUICulture.Name,
            HeartbeatIntervalSeconds = config?.HeartbeatIntervalSeconds ?? PluginConfiguration.DefaultHeartbeatIntervalSeconds,
            PluginMetrics = new HeartbeatPluginMetrics
            {
                QueueDepth = metrics.QueueDepth,
                Retries = metrics.RetryAttempts,
                LastHttpCode = metrics.LastHttpCode,
                CoalescedProgressEvents = metrics.CoalescedProgressEvents,
            },
        };
    }

    private static bool IsConfigurationReadyForSend(PluginConfiguration config, out string reason)
    {
        if (string.IsNullOrWhiteSpace(config.JellyTrackUrl))
        {
            reason = "JellyTrack URL is empty";
            return false;
        }

        var apiKey = config.ApiKey?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            reason = "API key is empty";
            return false;
        }

        if (string.Equals(apiKey, "jt_xxxxxxxxxxxx", StringComparison.OrdinalIgnoreCase))
        {
            reason = "API key still uses placeholder value";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private int GetHeartbeatIntervalSeconds()
    {
        var configured = Plugin.Instance?.Configuration.HeartbeatIntervalSeconds
            ?? PluginConfiguration.DefaultHeartbeatIntervalSeconds;

        var normalized = PluginConfiguration.NormalizeHeartbeatIntervalSeconds(configured);
        if (configured != normalized)
        {
            _logger.LogWarning(
                "Configured heartbeat interval {ConfiguredSeconds}s is legacy/invalid. Forcing default interval of {DefaultSeconds}s.",
                configured,
                PluginConfiguration.DefaultHeartbeatIntervalSeconds);
        }

        return normalized;
    }

    private void MigrateLegacyHeartbeatIntervalIfNeeded()
    {
        var plugin = Plugin.Instance;
        var config = plugin?.Configuration;
        if (plugin is null || config is null)
        {
            return;
        }

        var configured = config.HeartbeatIntervalSeconds;
        var normalized = PluginConfiguration.NormalizeHeartbeatIntervalSeconds(configured);
        if (configured == normalized)
        {
            return;
        }

        config.HeartbeatIntervalSeconds = normalized;
        _logger.LogWarning(
            "Migrating legacy heartbeat interval from {ConfiguredSeconds}s to {DefaultSeconds}s.",
            configured,
            normalized);

        TryPersistConfigurationMigration(plugin, config);
    }

    private void TryPersistConfigurationMigration(Plugin plugin, PluginConfiguration config)
    {
        try
        {
            plugin.UpdateConfiguration(config);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Heartbeat interval migration applied in memory but persistence failed.");
        }
    }

    private void LogContainerLocalhostHint(string? configuredUrl)
    {
        if (!Uri.TryCreate(configuredUrl, UriKind.Absolute, out var uri))
        {
            return;
        }

        var host = uri.Host?.Trim().ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1")
        {
            _logger.LogWarning(
                "JellyTrack URL uses localhost ({Url}). If Jellyfin runs in Docker, localhost points to the Jellyfin container itself. Use host IP, host.docker.internal, or a Docker service name.",
                configuredUrl);
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // The hosted loop owns periodic/startup delivery. Keep manual execution available.
        return Array.Empty<TaskTriggerInfo>();
    }

    public void Dispose()
    {
        _backgroundCts?.Cancel();
        _backgroundCts?.Dispose();
        _sendLock.Dispose();
    }
}
