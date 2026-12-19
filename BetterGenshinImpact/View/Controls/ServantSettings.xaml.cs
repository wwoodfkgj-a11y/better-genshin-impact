using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Servant;

namespace BetterGenshinImpact.View.Controls;

public partial class ServantSettings : UserControl
{
    public ServantSettings() => InitializeComponent();

    private void ResetSearch(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config)
            config.ServantSearchScript = ServantScript.DefaultSearch;
    }

    private void ResetNormal(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config)
            config.ServantNormalScript = ServantScript.DefaultNormal;
    }
}
