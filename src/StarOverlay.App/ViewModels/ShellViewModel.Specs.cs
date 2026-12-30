using System.Collections.ObjectModel;
using System.Globalization;
using StarOverlay.Core;
using StarOverlay.Framework;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace StarOverlay.App.ViewModels;

/// <summary>One line of the saved detailed-job list.</summary>
public sealed class SpecRowViewModel(SpecRow row)
{
    public string Title { get; } = $"{row.Id} · {row.Spec}";

    /// <summary>The fight power and the far sea gear; empty (and not shown) when neither is known.</summary>
    public string Detail { get; } = Describe(row);

    public bool HasDetail => Detail.Length > 0;

    static string Describe(SpecRow row)
    {
        var parts = new List<string>();
        if (row.FightPoint > 0) parts.Add("전투력 " + row.FightPoint.ToString("N0", CultureInfo.InvariantCulture));
        if (row.FarSea) parts.Add("먼바다");
        return string.Join(" · ", parts);
    }
}

public partial class ShellViewModel
{
    private readonly string _specPath;

    /// <summary>The detailed jobs the service has saved as confirmed (spec.db), shown read-only, by uid. Rows an old version only guessed stay in the file and are left out.</summary>
    public ObservableCollection<SpecRowViewModel> Specs { get; } = [];

    public bool HasSpecs => Specs.Count > 0;

    [ObservableProperty]
    private string _specsText = "";

    [RelayCommand]
    private void RefreshSpecs()
    {
        var rows = SpecStore.ReadAll(_specPath).Where(row => row.Confirmed).ToList();
        Specs.Clear();
        foreach (var row in rows) Specs.Add(new SpecRowViewModel(row));
        SpecsText = rows.Count == 0
            ? "아직 저장된 세부직업이 없습니다. 게임에서 만난 캐릭터의 세부직업을 확인하면 쌓입니다."
            : $"세부직업 {rows.Count.ToString("N0", CultureInfo.InvariantCulture)}명이 저장되어 있습니다. (캐릭터 번호 · 세부직업)";
        OnPropertyChanged(nameof(HasSpecs));
    }

    private static string DefaultSpecPath() => Path.Combine(AppStorage.Root(), "spec.db");
}
