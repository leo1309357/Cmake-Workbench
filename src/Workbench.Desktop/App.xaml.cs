using System.ComponentModel;
using System.Windows;

namespace Workbench.Desktop;

public partial class App : Application
{
    private ResourceDictionary? highContrastPalette;

    protected override void OnStartup(StartupEventArgs e)
    {
        ApplySystemColors();
        SystemParameters.StaticPropertyChanged += SystemParametersChanged;
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= SystemParametersChanged;
        base.OnExit(e);
    }

    private void SystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(ApplySystemColors);
    }

    private void ApplySystemColors()
    {
        if (SystemParameters.HighContrast && highContrastPalette is null)
        {
            highContrastPalette = new ResourceDictionary
            {
                Source = new Uri("LoMA.HighContrast.xaml", UriKind.Relative)
            };
            Resources.MergedDictionaries.Add(highContrastPalette);
        }
        else if (!SystemParameters.HighContrast && highContrastPalette is not null)
        {
            Resources.MergedDictionaries.Remove(highContrastPalette);
            highContrastPalette = null;
        }
    }
}
