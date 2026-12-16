using System.Windows;
using System.Windows.Controls;
using IxxatCanTool.Can;
using IxxatCanTool.ViewModels;

namespace IxxatCanTool.Controls;

/// <summary>
/// The "Keypad Config" tab. The main window calls <see cref="Initialize"/> once, handing it
/// a provider for the live adapter (which may be swapped/reconnected), so this panel stays
/// decoupled from the rest of the app. Buttons call the view model directly (the app uses
/// code-behind handlers rather than ICommand bindings).
/// </summary>
public partial class KeypadConfigView : UserControl
{
    private KeypadConfigViewModel? _vm;

    public KeypadConfigView() => InitializeComponent();

    public void Initialize(Func<ICanAdapter?> busProvider)
    {
        _vm = new KeypadConfigViewModel(busProvider);
        DataContext = _vm;
    }

    private async void OnReadIdentity(object s, RoutedEventArgs e) { if (_vm != null) await _vm.ReadIdentityAsync(); }
    private async void OnSetNodeId(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetNodeIdAsync(); }
    private async void OnSetBaud(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetBaudAsync(); }
    private async void OnSetIndicator(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetIndicatorBrightnessAsync(); }
    private async void OnSetIndicatorDefault(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetDefaultIndicatorBrightnessAsync(); }
    private async void OnSetBacklightBrightness(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetBacklightBrightnessAsync(); }
    private async void OnSetBacklightColor(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetBacklightColorAsync(); }
    private async void OnSetBootup(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetBootupAsync(); }
    private async void OnSetActiveOnStartup(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetActiveOnStartupAsync(); }
    private async void OnSetDemo(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetDemoAsync(); }
    private async void OnSetStartupShow(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetStartupShowAsync(); }
    private async void OnSetHeartbeat(object s, RoutedEventArgs e) { if (_vm != null) await _vm.SetHeartbeatAsync(); }
    private async void OnRestoreDefaults(object s, RoutedEventArgs e) { if (_vm != null) await _vm.RestoreDefaultsAsync(); }

    private void OnNmtStart(object s, RoutedEventArgs e) => _vm?.NmtStart();
    private void OnNmtPreOp(object s, RoutedEventArgs e) => _vm?.NmtPreOp();
    private void OnNmtReset(object s, RoutedEventArgs e) => _vm?.NmtReset();
    private void OnNmtStop(object s, RoutedEventArgs e) => _vm?.NmtStop();

    private void OnLedOn(object s, RoutedEventArgs e) => _vm?.SendLedOn();
    private void OnLedBlink(object s, RoutedEventArgs e) => _vm?.SendLedBlink();
    private void OnIndBright(object s, RoutedEventArgs e) => _vm?.SendIndBright();
    private void OnBacklight(object s, RoutedEventArgs e) => _vm?.SendBacklight();
}
