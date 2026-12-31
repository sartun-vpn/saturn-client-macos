using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Saturn.Core.Models;
using Saturn.Core.Toml;
using Saturn.Core.Utils;
using Saturn.Mac.App.Services;

namespace Saturn.Mac.App;

public sealed class App : Application
{
    private static readonly TimeSpan ShutdownDisconnectTimeout = TimeSpan.FromSeconds(15);
    private int _shutdownInProgress;
    private volatile bool _shutdownReady;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MacAppServices.Initialize();
            AppLog.Start();
            MacAppServices.Connection.RecoverStaleSession();

            HookProtocolActivation();

            desktop.MainWindow = new MainWindow(MacAppServices.Main);
            desktop.ShutdownRequested += (_, e) =>
            {
                if (_shutdownReady || MacAppServices.Connection == null ||
                    MacAppServices.Connection.State == ConnectionState.Disconnected)
                    return;

                e.Cancel = true;
                if (Interlocked.CompareExchange(ref _shutdownInProgress, 1, 0) != 0) return;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await MacAppServices.Connection.DisconnectAsync()
                            .WaitAsync(ShutdownDisconnectTimeout)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("app", "Shutdown disconnect warning: " + ex.Message);
                    }
                    finally
                    {
                        _shutdownReady = true;
                        Dispatcher.UIThread.Post(() => desktop.Shutdown());
                    }
                });
            };
            desktop.Exit += (_, _) =>
            {
                try
                {
                    if (MacAppServices.Connection != null &&
                        MacAppServices.Connection.State != ConnectionState.Disconnected)
                    {
                        Task.Run(() => MacAppServices.Connection.DisconnectAsync())
                            .Wait(ShutdownDisconnectTimeout);
                    }
                }
                catch { /* ignore */ }
                try { MacAppServices.Main?.Dispose(); } catch { /* ignore */ }
            };

            Dispatcher.UIThread.Post(async () =>
            {
                if (MacAppServices.UndecryptableSecretsDetected)
                {
                    new MacDialogService().Info("Keychain access issue",
                        "Some saved secrets could not be decrypted from macOS Keychain. " +
                        "Backup copies (.undecryptable.bak) were preserved in the Saturn data folder.");
                }
                await HandleStartupArgsAsync(Program.StartupArgs);
            }, DispatcherPriority.Background);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void HookProtocolActivation()
    {
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, args) =>
            {
                if (args is ProtocolActivatedEventArgs proto && proto.Uri != null)
                    Dispatcher.UIThread.Post(() => _ = HandleDeepLinkAsync(proto.Uri.ToString()));
            };
        }
    }

    private static async Task HandleStartupArgsAsync(string[] args)
    {
        if (args.Length == 0) return;
        try
        {
            var modeArg = FindArg(args, "--mode");
            if (string.Equals(modeArg, "tun", StringComparison.OrdinalIgnoreCase))
            {
                MacAppServices.State.Settings.Mode = ConnectionMode.Tun;
                MacAppServices.State.SaveSettings();
                MacAppServices.Main.Dashboard.RaiseProfile();
            }
            else if (string.Equals(modeArg, "proxy", StringComparison.OrdinalIgnoreCase))
            {
                MacAppServices.State.Settings.Mode = ConnectionMode.Proxy;
                MacAppServices.State.SaveSettings();
                MacAppServices.Main.Dashboard.RaiseProfile();
            }

            var import = FindArg(args, "--import");
            if (!string.IsNullOrWhiteSpace(import))
            {
                var text = File.Exists(import) ? File.ReadAllText(import) : import;
                await HandleDeepLinkAsync(text);
            }

            var connect = FindArg(args, "--connect-profile");
            Profile? profile = null;
            if (Guid.TryParse(connect, out var id))
                profile = MacAppServices.State.FindProfile(id);
            else if (MacAppServices.State.Settings.AutoConnect && (args.Contains("--autostart") || args.Contains("--elevated")))
            {
                var autoId = MacAppServices.State.Settings.AutoConnectProfileId;
                profile = autoId != null
                    ? MacAppServices.State.FindProfile(autoId.Value)
                    : MacAppServices.State.SelectedProfile;
            }
            else if (args.Contains("--elevated") && MacAppServices.State.SelectedProfile != null)
            {
                profile = MacAppServices.State.SelectedProfile;
            }

            if (profile != null)
            {
                MacAppServices.State.SelectProfile(profile);
                MacAppServices.Main.Dashboard.NotifyProfileChanged();
                await MacAppServices.Main.Dashboard.ConnectProfileAsync(profile);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("app", "Startup argument error: " + ex.Message);
        }
    }

    private static MainWindow? ActiveMainWindow =>
        (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    internal static async Task HandleDeepLinkAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var result = await MacAppServices.Connection.Invites.HandleAsync(text.Trim());
            if (result.ProfileSaved && result.Import?.Mode is { } mode)
            {
                MacAppServices.State.Settings.Mode = mode;
                MacAppServices.State.SaveSettings();
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                MacAppServices.Main.Servers.Reload();
                MacAppServices.Main.Dashboard.NotifyProfileChanged();
                if (result.ProfileSaved) MacAppServices.Main.Navigate("dashboard");
                if (ActiveMainWindow is { } window)
                {
                    window.ShowInviteStatus(result);
                }
                else if (!result.ProfileSaved)
                {
                    new MacDialogService().Info("Import error", Humanize.FriendlyError(result.Error ?? result.Message));
                }
                else if (result.Revoked)
                {
                    new MacDialogService().Info("Subscription revoked",
                        "The profile was kept, but the invite link was revoked or is invalid.\n\n" + (result.Error ?? ""));
                }
                else if (result.Error != null)
                {
                    new MacDialogService().Info("Subscription failed to load",
                        "The profile was saved. Refresh the subscription later.\n\n" + result.Error);
                }
            });
            if (!string.IsNullOrWhiteSpace(result.Warning))
                AppLog.Warn("deeplink", result.Warning);
        }
        catch (Exception ex)
        {
            AppLog.Warn("deeplink", "Import failed: " + ex.Message);
            if (ActiveMainWindow is { } window)
                window.ShowStatus("Import failed: " + Humanize.FriendlyError(ex.Message), error: true);
            else
                new MacDialogService().Info("Import error", Humanize.FriendlyError(ex.Message));
        }
    }

    private static string? FindArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : null;
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }
}
