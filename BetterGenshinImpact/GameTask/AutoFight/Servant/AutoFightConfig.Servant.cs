using BetterGenshinImpact.GameTask.AutoFight.Servant;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoFight;

public partial class AutoFightConfig
{
    [ObservableProperty] private bool _servantRedOnly;
    [ObservableProperty] private bool _servantAutoEnabled;
    [ObservableProperty] private int _servantCollectPercent = 60;
    [ObservableProperty] private double _servantResetSeconds = 5;
    [ObservableProperty] private double _servantBeforeCheckSeconds = 0.4;
    [ObservableProperty] private string _servantSearchScript = ServantScript.DefaultSearch;
    [ObservableProperty] private string _servantNormalScript = ServantScript.DefaultNormal;
}
