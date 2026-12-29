using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Saturn.Core.Models;
using Saturn.Core.Toml;
using Saturn.Presentation.Services;
using Saturn.Presentation.ViewModels;

namespace Saturn.Mac.App.Dialogs;

internal static class MacEditorDialogs
{
    private static bool IsLight =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    private static IBrush BgBrush => new SolidColorBrush(Color.Parse(IsLight ? "#EEF3FB" : "#141E33"));
    private static IBrush CardBrush => new SolidColorBrush(Color.Parse(IsLight ? "#FFFFFF" : "#1B263F"));
    private static IBrush FgPrimary => new SolidColorBrush(Color.Parse(IsLight ? "#0E192D" : "#F4F7FC"));
    private static IBrush FgSecondary => new SolidColorBrush(Color.Parse(IsLight ? "#455875" : "#94A3B8"));
    private static IBrush DangerBrush => new SolidColorBrush(Color.Parse("#FB7185"));
    private static IBrush AccentBrush => new SolidColorBrush(Color.Parse("#5B8DEF"));

    public static Profile? ShowProfileDialog(Window owner, Profile? existing, string title, IClipboardService clipboard)
    {
        var vm = new ProfileEditorViewModel(existing, title, clipboard);
        Profile? result = null;
        var frame = new DispatcherFrame();

        var dialog = new Window
        {
            Title = vm.Title,
            Width = 460,
            MaxHeight = 680,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = BgBrush,
        };

        var nameBox = MakeBox(vm.Name, "Server name");
        var subBox = MakeBox(vm.SubscriptionUrl, "https://.../s/token (optional)");
        var refreshBtn = new Button { Content = "↻ Refresh", Padding = new Thickness(10, 6) };
        var addressesBox = MakeMultilineBox(vm.AddressesText, "host:port (one per line)", 64);
        var sniBox = MakeBox(vm.Sni, vm.SniPlaceholder);
        var pinBox = MakeBox(vm.PinSha256, "64-char SHA-256 hex pin (optional)");
        var privKeyBox = MakeBox(vm.DevicePrivateKey, "64-char Ed25519 private key hex");
        var genBtn = new Button { Content = "Generate", Padding = new Thickness(10, 6) };
        var pubKeyBox = MakeBox(vm.DevicePublicKey, "Derived public key");
        pubKeyBox.IsReadOnly = true;
        var copyPubBtn = new Button { Content = "Copy", Padding = new Thickness(10, 6) };
        var enrollBox = MakeBox(vm.EnrollGrant, "Enrollment grant (optional)");
        var transportBox = new ComboBox
        {
            ItemsSource = vm.TransportOptions,
            SelectedIndex = Math.Clamp(vm.TransportIndex, 0, Math.Max(0, vm.TransportOptions.Count - 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var stealthCheck = new CheckBox { Content = "Stealth TLS (H3/H2 decoy)", IsChecked = vm.Stealth, Foreground = FgPrimary };
        var padCheck = new CheckBox { Content = "Packet padding", IsChecked = vm.Padding, Foreground = FgPrimary };
        var ipv6Check = new CheckBox { Content = "Endpoint supports IPv6", IsChecked = vm.HasIpv6, Foreground = FgPrimary };
        var dnsBox = MakeMultilineBox(vm.DnsText, "DNS upstreams (optional)", 52);
        var groupBox = MakeBox(vm.Group, "Group (optional)");
        var notesBox = MakeBox(vm.Notes, "Notes (optional)");
        var statusText = new TextBlock { FontSize = 11.5, Foreground = FgSecondary, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var errorText = new TextBlock { FontSize = 12, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        void SyncFromVm()
        {
            nameBox.Text = vm.Name;
            subBox.Text = vm.SubscriptionUrl;
            addressesBox.Text = vm.AddressesText;
            sniBox.Text = vm.Sni;
            pinBox.Text = vm.PinSha256;
            privKeyBox.Text = vm.DevicePrivateKey;
            pubKeyBox.Text = vm.DevicePublicKey;
            enrollBox.Text = vm.EnrollGrant;
            transportBox.SelectedIndex = vm.TransportIndex;
            stealthCheck.IsChecked = vm.Stealth;
            padCheck.IsChecked = vm.Padding;
            ipv6Check.IsChecked = vm.HasIpv6;
            dnsBox.Text = vm.DnsText;
            statusText.Text = vm.Status;
            statusText.IsVisible = vm.HasStatus;
            errorText.Text = vm.Error ?? "";
            errorText.IsVisible = vm.HasError;
        }

        void SyncToVm()
        {
            vm.Name = nameBox.Text ?? "";
            vm.SubscriptionUrl = subBox.Text ?? "";
            vm.AddressesText = addressesBox.Text ?? "";
            vm.Sni = sniBox.Text ?? "";
            vm.PinSha256 = pinBox.Text ?? "";
            vm.DevicePrivateKey = privKeyBox.Text ?? "";
            vm.EnrollGrant = enrollBox.Text ?? "";
            vm.TransportIndex = Math.Max(0, transportBox.SelectedIndex);
            vm.Stealth = stealthCheck.IsChecked == true;
            vm.Padding = padCheck.IsChecked == true;
            vm.HasIpv6 = ipv6Check.IsChecked == true;
            vm.DnsText = dnsBox.Text ?? "";
            vm.Group = groupBox.Text ?? "";
            vm.Notes = notesBox.Text ?? "";
        }

        vm.PropertyChanged += (_, e) => Dispatcher.UIThread.Post(() =>
        {
            if (e.PropertyName is nameof(ProfileEditorViewModel.Sni) or
                nameof(ProfileEditorViewModel.AddressesText) or
                nameof(ProfileEditorViewModel.PinSha256) or
                nameof(ProfileEditorViewModel.DevicePrivateKey) or
                nameof(ProfileEditorViewModel.EnrollGrant) or
                nameof(ProfileEditorViewModel.TransportIndex) or
                nameof(ProfileEditorViewModel.Stealth) or
                nameof(ProfileEditorViewModel.Padding) or
                nameof(ProfileEditorViewModel.HasIpv6) or
                nameof(ProfileEditorViewModel.DnsText) or
                nameof(ProfileEditorViewModel.Name))
            {
                SyncFromVm();
                return;
            }
            pubKeyBox.Text = vm.DevicePublicKey;
            copyPubBtn.IsEnabled = !string.IsNullOrWhiteSpace(vm.DevicePublicKey);
            refreshBtn.IsEnabled = !vm.IsBusy && !string.IsNullOrWhiteSpace(subBox.Text);
            statusText.Text = vm.Status;
            statusText.IsVisible = vm.HasStatus;
            errorText.Text = vm.Error ?? "";
            errorText.IsVisible = vm.HasError;
        });

        genBtn.Click += (_, _) =>
        {
            vm.GenerateKeypairCommand.Execute(null);
            privKeyBox.Text = vm.DevicePrivateKey;
            pubKeyBox.Text = vm.DevicePublicKey;
        };
        copyPubBtn.Click += (_, _) => vm.CopyPublicKeyCommand.Execute(null);
        refreshBtn.Click += (_, _) =>
        {
            SyncToVm();
            vm.RefreshSubscriptionCommand.Execute(null);
        };

        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(14, 7) };
        cancelBtn.Click += (_, _) => { result = null; dialog.Close(); };

        var saveBtn = new Button
        {
            Content = "Save",
            Padding = new Thickness(16, 7),
            Background = AccentBrush,
            Foreground = Brushes.White,
        };
        saveBtn.Click += (_, _) =>
        {
            SyncToVm();
            if (vm.TryBuild(out var built, out var err))
            {
                result = built;
                dialog.Close();
            }
            else
            {
                vm.ShowError(err);
                errorText.Text = err;
                errorText.IsVisible = true;
            }
        };

        refreshBtn.Margin = new Thickness(8, 0, 0, 0);
        var subRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(subBox, 0); Grid.SetColumn(refreshBtn, 1);
        subRow.Children.Add(subBox); subRow.Children.Add(refreshBtn);

        genBtn.Margin = new Thickness(8, 0, 0, 0);
        var privRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(privKeyBox, 0); Grid.SetColumn(genBtn, 1);
        privRow.Children.Add(privKeyBox); privRow.Children.Add(genBtn);

        copyPubBtn.Margin = new Thickness(8, 0, 0, 0);
        var pubRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(pubKeyBox, 0); Grid.SetColumn(copyPubBtn, 1);
        pubRow.Children.Add(pubKeyBox); pubRow.Children.Add(copyPubBtn);

        var form = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeLabel("Name"), nameBox,
                MakeLabel("Subscription URL"), subRow,
                MakeLabel("Server addresses"), addressesBox,
                MakeLabel("SNI"), sniBox,
                MakeLabel("TLS SHA-256 pin"), pinBox,
                MakeLabel("Device private key"), privRow,
                MakeLabel("Device public key"), pubRow,
                MakeLabel("Enrollment grant"), enrollBox,
                MakeLabel("Transport"), transportBox,
                stealthCheck, padCheck, ipv6Check,
                MakeLabel("DNS upstreams"), dnsBox,
                MakeLabel("Group"), groupBox,
                MakeLabel("Notes"), notesBox,
                statusText, errorText,
            }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { cancelBtn, saveBtn },
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Margin = new Thickness(20),
        };
        var heading = new TextBlock
        {
            Text = vm.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = FgPrimary,
            Margin = new Thickness(0, 0, 0, 10),
        };
        var scroll = new ScrollViewer { Content = form, MaxHeight = 520 };
        Grid.SetRow(heading, 0);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(buttons, 2);
        root.Children.Add(heading);
        root.Children.Add(scroll);
        root.Children.Add(buttons);
        dialog.Content = root;

        dialog.Closed += (_, _) => frame.Continue = false;
        _ = dialog.ShowDialog(owner);
        Dispatcher.UIThread.PushFrame(frame);
        return result;
    }

    public static RoutingRule? ShowRuleDialog(Window owner, RoutingRule? existing)
    {
        var vm = new RuleEditorViewModel(existing);
        RoutingRule? result = null;
        var frame = new DispatcherFrame();

        var dialog = new Window
        {
            Title = vm.Title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = BgBrush,
        };

        var nameBox = MakeBox(vm.Name, "Rule name (optional)");
        var targetBox = new ComboBox
        {
            ItemsSource = vm.TargetOptions,
            SelectedIndex = Math.Clamp(vm.TargetIndex, 0, Math.Max(0, vm.TargetOptions.Count - 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var protocolBox = new ComboBox
        {
            ItemsSource = vm.ProtocolOptions,
            SelectedIndex = Math.Clamp(vm.ProtocolIndex, 0, Math.Max(0, vm.ProtocolOptions.Count - 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var actionBox = new ComboBox
        {
            ItemsSource = vm.ActionOptions,
            SelectedIndex = Math.Clamp(vm.ActionIndex, 0, Math.Max(0, vm.ActionOptions.Count - 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var valueBox = MakeMultilineBox(vm.Value, vm.ValueExample, 68);
        var hintText = new TextBlock { Text = vm.ValueHint, FontSize = 11.5, Foreground = FgSecondary, TextWrapping = TextWrapping.Wrap };
        var enabledCheck = new CheckBox { Content = "Enabled", IsChecked = vm.Enabled, Foreground = FgPrimary };
        var notesBox = MakeBox(vm.Notes, "Notes (optional)");
        var errorText = new TextBlock { FontSize = 12, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        targetBox.SelectionChanged += (_, _) =>
        {
            vm.TargetIndex = Math.Max(0, targetBox.SelectedIndex);
            valueBox.Watermark = vm.ValueExample;
            hintText.Text = vm.ValueHint;
        };

        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(14, 7) };
        cancelBtn.Click += (_, _) => { result = null; dialog.Close(); };

        var saveBtn = new Button
        {
            Content = "Save",
            Padding = new Thickness(16, 7),
            Background = AccentBrush,
            Foreground = Brushes.White,
        };
        saveBtn.Click += (_, _) =>
        {
            vm.Name = nameBox.Text ?? "";
            vm.TargetIndex = Math.Max(0, targetBox.SelectedIndex);
            vm.ProtocolIndex = Math.Max(0, protocolBox.SelectedIndex);
            vm.ActionIndex = Math.Max(0, actionBox.SelectedIndex);
            vm.Value = valueBox.Text ?? "";
            vm.Enabled = enabledCheck.IsChecked == true;
            vm.Notes = notesBox.Text ?? "";

            if (vm.TryBuild(out var built, out var err))
            {
                result = built;
                dialog.Close();
            }
            else
            {
                vm.ShowError(err);
                errorText.Text = err;
                errorText.IsVisible = true;
            }
        };

        dialog.Content = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = vm.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = FgPrimary },
                MakeLabel("Name"), nameBox,
                MakeLabel("Match type"), targetBox,
                MakeLabel("Protocol"), protocolBox,
                MakeLabel("Action"), actionBox,
                MakeLabel("Value"), valueBox,
                hintText,
                enabledCheck,
                MakeLabel("Notes"), notesBox,
                errorText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 8, 0, 0),
                    Children = { cancelBtn, saveBtn },
                },
            },
        };

        dialog.Closed += (_, _) => frame.Continue = false;
        _ = dialog.ShowDialog(owner);
        Dispatcher.UIThread.PushFrame(frame);
        return result;
    }

    public static ImportResult? ShowImportDialog(
        Window owner,
        string initialText,
        bool subscriptionMode,
        IClipboardService clipboard)
    {
        var vm = new ImportViewModel(initialText, clipboard);
        ImportResult? result = null;
        var frame = new DispatcherFrame();

        var dialog = new Window
        {
            Title = subscriptionMode ? "Add subscription" : "Import configuration",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = BgBrush,
        };

        var watermark = subscriptionMode
            ? "https://example.com/s/<token>"
            : "saturn://v1?... or https://... or TOML configuration";
        var inputBox = MakeMultilineBox(vm.Text, watermark, 110);
        var kindText = new TextBlock { Text = vm.Kind, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = AccentBrush, IsVisible = vm.IsValid };
        var previewBox = new Border
        {
            Background = CardBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            IsVisible = vm.IsValid,
            Child = new TextBlock { Text = vm.Preview, FontSize = 12, Foreground = FgPrimary, TextWrapping = TextWrapping.Wrap },
        };
        var errorText = new TextBlock { Text = vm.Error, FontSize = 12, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap, IsVisible = vm.HasError };

        var pasteBtn = new Button { Content = "From clipboard", Padding = new Thickness(12, 7) };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(14, 7) };
        var importBtn = new Button
        {
            Content = "Import",
            Padding = new Thickness(16, 7),
            Background = AccentBrush,
            Foreground = Brushes.White,
            IsEnabled = vm.IsValid,
        };

        void RefreshPreview()
        {
            kindText.Text = vm.Kind;
            kindText.IsVisible = vm.IsValid;
            if (previewBox.Child is TextBlock tb) tb.Text = vm.Preview;
            previewBox.IsVisible = vm.IsValid;
            errorText.Text = vm.Error;
            errorText.IsVisible = vm.HasError;
            importBtn.IsEnabled = vm.IsValid;
        }

        vm.PropertyChanged += (_, e) => Dispatcher.UIThread.Post(() =>
        {
            if (e.PropertyName == nameof(ImportViewModel.Text) && inputBox.Text != vm.Text)
                inputBox.Text = vm.Text;
            RefreshPreview();
        });

        inputBox.TextChanged += (_, _) =>
        {
            if (vm.Text != (inputBox.Text ?? ""))
                vm.Text = inputBox.Text ?? "";
            RefreshPreview();
        };

        pasteBtn.Click += (_, _) => vm.PasteCommand.Execute(null);
        cancelBtn.Click += (_, _) => { result = null; dialog.Close(); };
        importBtn.Click += (_, _) =>
        {
            vm.Parse();
            if (vm.IsValid && vm.Result != null)
            {
                result = vm.Result;
                dialog.Close();
            }
            else
            {
                RefreshPreview();
            }
        };

        dialog.Content = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = dialog.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = FgPrimary },
                inputBox,
                kindText,
                previewBox,
                errorText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 6, 0, 0),
                    Children = { pasteBtn, cancelBtn, importBtn },
                },
            },
        };

        dialog.Closed += (_, _) => frame.Continue = false;
        _ = dialog.ShowDialog(owner);
        Dispatcher.UIThread.PushFrame(frame);
        return result;
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = FgSecondary,
    };

    private static TextBox MakeBox(string text, string watermark) => new()
    {
        Text = text,
        Watermark = watermark,
    };

    private static TextBox MakeMultilineBox(string text, string watermark, double height) => new()
    {
        Text = text,
        Watermark = watermark,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = height,
    };
}
