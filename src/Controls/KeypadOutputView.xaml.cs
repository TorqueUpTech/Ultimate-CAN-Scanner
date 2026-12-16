using System.Windows;
using System.Windows.Controls;
using IxxatCanTool.Can;
using IxxatCanTool.ViewModels;

namespace IxxatCanTool.Controls;

/// <summary>
/// The "Keypad Output" tab - the ECU end of keypad LED control, driving a real keypad over
/// the live adapter. The main window calls <see cref="Initialize"/> once with a provider for
/// the live bus. Buttons call the view model directly (code-behind handlers, matching the
/// Keypad Config tab).
/// </summary>
public partial class KeypadOutputView : UserControl
{
    private KeypadOutputViewModel? _vm;

    public KeypadOutputView() => InitializeComponent();

    public void Initialize(Func<ICanAdapter?> busProvider)
    {
        _vm = new KeypadOutputViewModel(busProvider);
        DataContext = _vm;
    }

    private void OnKeyClick(object s, RoutedEventArgs e)
    {
        if (_vm != null && s is Button { DataContext: KeyCell cell }) _vm.CycleKey(cell);
    }

    private void OnNmtStart(object s, RoutedEventArgs e) => _vm?.NmtStart();
    private void OnAllOn(object s, RoutedEventArgs e) => _vm?.AllOn();
    private void OnAllOff(object s, RoutedEventArgs e) => _vm?.AllOff();
    private void OnSetBacklight(object s, RoutedEventArgs e) => _vm?.SetBacklight();
}
