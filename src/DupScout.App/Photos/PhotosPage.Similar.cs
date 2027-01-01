using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;
using Microsoft.Win32;

namespace DupScout.App.Photos;

/// <summary>Similar: pick a photo, see the photos that look most like it, with words ("very similar", "similar", "loosely similar") and never a percentage or the word duplicate.</summary>
public partial class PhotosPage
{
    private string? _simQuery;
    private IReadOnlyList<PhotoHit> _simHits = Array.Empty<PhotoHit>();
    private SimilarityBand? _simBand;
    private bool _simBusy;
    private List<PhotoCard> _simCards = new();
    private IEnumerable<PhotoCard> SimCards => _simCards;

    private async void ChoosePhoto_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose a photo", Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.tif;*.tiff;*.heic|All files|*.*" };
        if (dlg.ShowDialog() == true) await ShowSimilarTo(dlg.FileName);
    }

    private async void UseSelected_Click(object s, RoutedEventArgs e) { if (FirstSelected() is { } p) await ShowSimilarTo(p); }

    private async Task ShowSimilarTo(string path)
    {
        SetSection(Section.Similar);
        if (!Svc.Photos.Has(ModelRole.SimilarPhotos)) return;
        _simQuery = path; _simBand = null; _simBusy = true; _simHits = Array.Empty<PhotoHit>();
        QueryThumb.Path = path; QueryName.Text = System.IO.Path.GetFileName(path); QueryFolder.Text = System.IO.Path.GetDirectoryName(path) ?? "";
        RefreshSimilar();
        var roots = Roots.ToList();
        try { _simHits = await Task.Run(() => Svc.Photos.SimilarTo(path, roots, 240, 0.55f)); }
        catch (Exception ex) { Svc.Log.Error("Similar photos failed", ex); _simBusy = false; SetEmpty(SimEmpty, "", "Could not look for similar photos", ex.Message); SimEmpty.Visibility = Visibility.Visible; SimGrid.Visibility = Visibility.Collapsed; return; }
        if (_simQuery != path) return;
        _simBusy = false; RefreshSimilar();
    }

    private void RefreshSimilar()
    {
        SimChips.Children.Clear();
        var role = ModelRole.SimilarPhotos; var m = PhotoBrowse.ModelFor(role)!;
        var r = PhotoBrowse.ReadinessFor(Roots.Count, _catalog.Count, Svc.Photos.Has(role), _stats.Similar);
        UseSelectedBtn.IsEnabled = _sel.Count == 1;
        void Show(bool empty) { SimEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed; SimGrid.Visibility = empty ? Visibility.Collapsed : Visibility.Visible; if (empty) SimGrid.SetItems(Array.Empty<PhotoCard>()); }
        if (!Svc.Photos.Has(role)) { SetEmpty(SimEmpty, "", $"Similar photos needs {PhotoBrowse.ShortName(m)}", $"{m.WhatItDoes}\n\n{PhotoBrowse.InstallHint(role)}", ("Open AI models", true, GoModels)); Show(true); return; }
        if (r is Readiness.NoFolders or Readiness.NothingListed) { SetEmpty(SimEmpty, "", "Choose your photo folders first", "Similar photos compares a photo with the pictures in your folders, so DupScout needs to know where they are.", ("Open Library", true, GoLibrary)); Show(true); return; }
        if (r == Readiness.NotAnalysed) { SetEmpty(SimEmpty, "", "Your photos are not ready for this yet", $"{PhotoBrowse.ShortName(m)} is installed. Analyse your photos once with 'Photos that look alike' switched on.", ("Open Library", true, GoLibrary)); Show(true); return; }
        if (_simQuery == null) { SetEmpty(SimEmpty, "", "Pick a photo to see what looks like it", "Choose any picture, or tick one in Browse and press Find similar. You get the photos in your folders that look most like it: same scene, same kind of subject, nearby shots.", ("Choose a photo...", true, () => ChoosePhoto_Click(this, new RoutedEventArgs()))); Show(true); return; }
        if (_simBusy) { SetEmpty(SimEmpty, "", "Looking for photos that look alike...", "Comparing against your analysed photos."); Show(true); return; }
        if (_simHits.Count == 0) { SetEmpty(SimEmpty, "", "Nothing here looks much like this photo", "That can simply mean it is one of a kind in your folders. Photos that were not analysed yet cannot appear; check the Library."); Show(true); return; }

        var bands = _simHits.GroupBy(h => PhotoBrowse.Similarity(h.Score)).ToDictionary(g => g.Key, g => g.Count());
        ToggleButton Chip(string text, SimilarityBand? band)
        {
            var b = new ToggleButton { Content = text, Style = (Style)FindResource("FilterChip"), IsChecked = _simBand == band };
            AutomationProperties.SetName(b, text); b.Click += (_, _) => { _simBand = band; RefreshSimilar(); }; return b;
        }
        SimChips.Children.Add(Chip($"All  {_simHits.Count:N0}", null));
        foreach (var band in new[] { SimilarityBand.Very, SimilarityBand.Similar, SimilarityBand.Loose })
            if (bands.TryGetValue(band, out var n)) SimChips.Children.Add(Chip($"{PhotoBrowse.Words(band)}  {n:N0}", band));
        _simCards = _simHits.Where(h => _simBand == null || PhotoBrowse.Similarity(h.Score) == _simBand).Select(h => new PhotoCard(h.Path, PhotoBrowse.Words(PhotoBrowse.Similarity(h.Score)), "", h.FileId)).ToList();
        Show(false); SimGrid.SetItems(_simCards);
    }
}
