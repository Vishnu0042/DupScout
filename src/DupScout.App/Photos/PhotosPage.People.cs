using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DupScout.App.Photos.Logic;
using DupScout.App.Services;
using DupScout.Core.Ai;

namespace DupScout.App.Photos;

/// <summary>
/// People and pets (detection only) and manual albums / labels. Face features are off until the user turns them on; a face is stored as a box
/// (5 numbers), never as an embedding; names exist only when the user types them.
/// </summary>
public partial class PhotosPage
{
    // ================= people and pets =================
    private string _pplFilter = "people"; private bool _pplInit;
    private List<PhotoCard> _pplCards = new();
    private IEnumerable<PhotoCard> PplCards => _pplCards;
    private FaceDataSummary _faceData = new(0, 0, 0);
    private bool? _sideUser;      // null = automatic: the settings column shows while people features still need setting up, then steps aside for the faces

    /// <summary>Shows or hides the right-hand "settings and what is stored" column of the People section.</summary>
    private void ApplySide()
    {
        bool need = !Svc.Settings.PeopleFeaturesEnabled || !Svc.Photos.Has(ModelRole.FaceRecognition) || _faceData.FaceBoxes == 0;
        bool show = _sideUser ?? (need || Environment.GetEnvironmentVariable("DUPSCOUT_PPL_SIDE") == "1");
        PeopleSide.Visibility = show ? Visibility.Visible : Visibility.Collapsed; SideGap.Width = new GridLength(show ? 20 : 0); SideCol.Width = new GridLength(show ? 330 : 0);
        SideToggle.IsChecked = show;
    }
    private void SideToggle_Click(object s, RoutedEventArgs e) { _sideUser = SideToggle.IsChecked == true; ApplySide(); }

    private void AnalysePeople()
    {
        if (!Svc.Settings.PeopleFeaturesEnabled) { PeopleToggle.IsChecked = true; return; }
        FindFaces_Click(this, new RoutedEventArgs());
    }

    private void RefreshPeople()
    {
        if (!_pplInit) { _pplInit = true; if (Svc.Photos.Has(ModelRole.FaceRecognition)) _pplFilter = "who"; if (Environment.GetEnvironmentVariable("DUPSCOUT_PPL_FILTER") is { Length: > 0 } qf) _pplFilter = qf; }      // QA aid for screenshots
        ApplySide();
        bool who = _pplFilter == "who";
        _who.Visibility = who ? Visibility.Visible : Visibility.Collapsed;
        PplWho.IsChecked = who;
        if (who) { PplGrid.Visibility = Visibility.Collapsed; PplEmpty.Visibility = Visibility.Collapsed; PeopleCount.Text = ""; }
        bool on = Svc.Settings.PeopleFeaturesEnabled;
        var fm = PhotoBrowse.ModelFor(ModelRole.Faces)!; var om = PhotoBrowse.ModelFor(ModelRole.Objects)!;
        bool faceModel = Svc.Photos.Has(ModelRole.Faces);
        PeopleToggleHint.Text = on
            ? (faceModel ? "On. Faces are only searched for when you press the button below or analyse your photos." : PhotoBrowse.InstallHint(ModelRole.Faces) + " Albums and labels already work without it.")
            : $"Off. While it is off DupScout does not look for faces and no people are grouped. Turning it on needs {PhotoBrowse.ShortName(fm)} ({PhotoBrowse.SizeText(fm)}) and, to tell people apart, {PhotoBrowse.ShortName(PhotoBrowse.ModelFor(ModelRole.FaceRecognition)!)} ({PhotoBrowse.SizeText(PhotoBrowse.ModelFor(ModelRole.FaceRecognition)!)}). Everything stays on this computer.";
        FindFacesBtn.IsEnabled = on; ShowBoxesBtn.IsEnabled = on || Svc.Photos.Has(ModelRole.Objects);
        UpdatePrivacyText();
        if (who) { PeopleChips.Visibility = on ? Visibility.Visible : Visibility.Collapsed; PplPeople.IsChecked = PplPets.IsChecked = PplFaces.IsChecked = false; _who.Refresh(); return; }
        PeopleChips.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            SetEmpty(PplEmpty, "", "People features are off", $"Turn them on (switch on the right) to see where {PhotoBrowse.ShortName(fm)} finds faces and to make people labels. You choose every label yourself; DupScout never works out who anyone is.\n\nPhotos with people or pets in them are still available in Browse (Has people, Has a pet) because they come from the object finder, not from face detection.",
                ("Turn on people features", true, () => { PeopleToggle.IsChecked = true; }), ("Browse people and pets", false, () => SetSection(Section.Browse)));
            PplEmpty.Visibility = Visibility.Visible; PplGrid.Visibility = Visibility.Collapsed; PplGrid.SetItems(Array.Empty<PhotoCard>()); PeopleCount.Text = ""; return;
        }
        int people = _catalog.Count(p => p.People > 0), pets = _catalog.Count(p => p.Pets > 0), faces = _catalog.Count(p => p.Faces > 0);
        PplPeople.Content = $"People  {people:N0}"; PplPets.Content = $"Pets and animals  {pets:N0}"; PplFaces.Content = $"Face boxes  {faces:N0}";
        PplPeople.IsChecked = _pplFilter == "people"; PplPets.IsChecked = _pplFilter == "pets"; PplFaces.IsChecked = _pplFilter == "faces";
        bool objects = _stats.Objects > 0;
        if (_catalog.Count == 0)
        {
            SetEmpty(PplEmpty, "", "Choose your photo folders first", "People and pets are found in the pictures of your photo folders.", ("Open Library", true, GoLibrary)); PplEmpty.Visibility = Visibility.Visible; PplGrid.Visibility = Visibility.Collapsed; return;
        }
        if (_pplFilter != "faces" && !objects)
        {
            SetEmpty(PplEmpty, "", Svc.Photos.Has(ModelRole.Objects) ? "Your photos have not been checked for people and pets" : $"People and pets need {PhotoBrowse.ShortName(om)}",
                Svc.Photos.Has(ModelRole.Objects) ? $"Analyse your photos once with 'People, pets and things' switched on. {PhotoBrowse.ShortName(om)} spots 80 everyday kinds of things, including people and animals, and counts them. It does not know who anyone is." : $"{om.WhatItDoes}\n\n{PhotoBrowse.InstallHint(ModelRole.Objects)}",
                Svc.Photos.Has(ModelRole.Objects) ? ("Open Library", true, GoLibrary) : ("Open AI models", true, GoModels));
            PplEmpty.Visibility = Visibility.Visible; PplGrid.Visibility = Visibility.Collapsed; PeopleCount.Text = ""; PplGrid.SetItems(Array.Empty<PhotoCard>()); return;
        }
        if (_pplFilter == "faces" && _stats.Faces == 0)
        {
            SetEmpty(PplEmpty, "", faceModel ? "No face boxes yet" : $"Face boxes need {PhotoBrowse.ShortName(fm)}",
                faceModel ? "Press 'Find face boxes in my photos' on the right. It runs on the processor in a few minutes per thousand photos and stores only boxes." : $"{fm.WhatItDoes}\n\n{PhotoBrowse.InstallHint(ModelRole.Faces)}",
                faceModel ? ("Find face boxes", true, () => FindFaces_Click(this, new RoutedEventArgs())) : ("Open AI models", true, GoModels));
            PplEmpty.Visibility = Visibility.Visible; PplGrid.Visibility = Visibility.Collapsed; PeopleCount.Text = ""; PplGrid.SetItems(Array.Empty<PhotoCard>()); return;
        }
        var list = _pplFilter switch { "pets" => _catalog.Where(p => p.Pets > 0), "faces" => _catalog.Where(p => p.Faces > 0), _ => _catalog.Where(p => p.People > 0) };
        _pplCards = list.OrderByDescending(p => p.ModifiedUtc).Select(p => new PhotoCard(p.Path,
            _pplFilter == "pets" ? (p.Pets == 1 ? "1 pet or animal" : $"{p.Pets} pets or animals") : _pplFilter == "faces" ? (p.Faces == 1 ? "1 face box" : $"{p.Faces} face boxes") : (p.People == 1 ? "1 person" : $"{p.People} people"), "", p.Id)).ToList();
        if (_pplCards.Count == 0) { SetEmpty(PplEmpty, "", "None found", "No analysed photo has this. Detection is a best guess and can miss small or hidden subjects."); PplEmpty.Visibility = Visibility.Visible; PplGrid.Visibility = Visibility.Collapsed; PplGrid.SetItems(Array.Empty<PhotoCard>()); }
        else { PplEmpty.Visibility = Visibility.Collapsed; PplGrid.Visibility = Visibility.Visible; PplGrid.SetItems(_pplCards); }
        PeopleCount.Text = $"{_pplCards.Count:N0} photos  -  detection is a best guess, double-click to show a photo in Explorer, right-click for more";
    }

    private async void UpdatePrivacyText()
    {
        FaceDataSummary d;
        try { d = await Task.Run(() => Svc.Photos.FaceData()); } catch { d = new(0, 0, 0); }
        _faceData = d; ApplySide();
        int albums = Svc.Store.ListCollections("album").Count, labels = Svc.Store.ListCollections("person").Count;
        PrivacyText.Text = $"Faces: {d.FaceBoxes:N0} in {d.PhotosWithFaces:N0} photos ({Fmt.Bytes(d.Bytes)}). Each face is a box (5 numbers), five landmark points and, when the face is big enough, a 128-number template that lets DupScout tell which faces look alike. Templates are encrypted for your Windows account.\n\n" +
                           $"The object finder also keeps one box and a kind (person, dog, car...) for every thing it sees.\n\nYour own lists: {albums:N0} albums and {labels:N0} labels. Names exist only because you typed them.";
    }

    private void PeopleFilter_Click(object s, RoutedEventArgs e) { if (s is ToggleButton { Tag: string t }) { _pplFilter = t; RefreshPeople(); if (t != "who") PplWho.IsChecked = false; } }

    private void People_Changed(object s, RoutedEventArgs e)
    {
        if (_updating || !_inited) return;
        Svc.Settings.PeopleFeaturesEnabled = PeopleToggle.IsChecked == true; Svc.Settings.Save();
        if (_section == Section.People) RefreshPeople();
        if (_section == Section.Albums) RefreshCollections();
        else NewLabelBtn.IsEnabled = Svc.Settings.PeopleFeaturesEnabled;
    }

    private async void FindFaces_Click(object s, RoutedEventArgs e)
    {
        if (!Svc.Settings.PeopleFeaturesEnabled) { Dialogs.Info("Turn on people features", "Switch on 'People features' first."); return; }
        if (!Svc.Photos.Has(ModelRole.Faces)) { Dialogs.Info("Model needed", PhotoBrowse.InstallHint(ModelRole.Faces)); return; }
        if (Roots.Count == 0) { Dialogs.Info("Choose folders first", "Add your photo folders in the Library section."); return; }
        if (_pplFilter != "who") _pplFilter = "faces"; await RunIndex(new IndexOptions(false, false, false, true));
    }

    private void ShowBoxes_Click(object s, RoutedEventArgs e)
    {
        var p = FirstSelected();
        if (p == null) { Dialogs.Info("Select a photo", "Click a photo first (it gets a blue frame), then press this button."); return; }
        ShowBoxes(p);
    }

    private void ErasePeople_Click(object s, RoutedEventArgs e)
    {
        if (PhotoIndexJob.IsRunning) { Dialogs.Info("Analysis is running", "Stop the analysis first (or wait for it to finish), then erase the face data."); return; }
        if (!Dialogs.Confirm("Erase all face and people data?", "This deletes every stored face box, every face template, every person group with its names and every correction you made. Albums, the object results, your photos and everything else stay as they are. The older copies of DupScout's database (made before updates, or set aside when it was found damaged) are deleted as well, because they can hold the same data; anything else that only they hold goes with them. This cannot be undone.")) return;
        bool wiped = Svc.Photos.Groups.EraseAll(); FaceCrops.Clear(); _openCollection = null; _ = ReloadAsync(); Flash("All face and people data erased.");
        RefreshCollections();
        if (!wiped) Dialogs.Warn("The erase is not complete", "The face and people data was removed from DupScout, but some of it may still be readable in files on disk. Close other DupScout windows and programs that use its data folder, make sure the disk is not full, and press the erase button again.");
    }

    // ================= albums and labels =================
    private CollectionVm? _openCollection;
    private List<CollectionVm> _allCollections = new();
    private string? _labelKind;
    private List<PhotoCard> _collCards = new();
    private int _collVersion;

    private void RefreshCollections()
    {
        _allCollections = Svc.Store.ListCollections("album").Concat(Svc.Store.ListCollections("person")).Select(c => new CollectionVm(c.Id, c.Name, c.Kind, c.Items)).ToList();
        NewLabelBtn.IsEnabled = Svc.Settings.PeopleFeaturesEnabled;
        NewLabelBtn.ToolTip = Svc.Settings.PeopleFeaturesEnabled ? null : "Labels are a people feature. Turn on People features in the People and pets section.";
        ApplyLabelSearch();
    }

    private void ApplyLabelSearch()
    {
        var items = _allCollections.Select(c => new CollectionItem(c.Id, c.Name, c.Kind, c.Items)).ToList();
        var matched = PhotoBrowse.MatchCollections(items, LabelSearch.Text, string.IsNullOrEmpty(_labelKind) ? null : _labelKind);
        var byId = _allCollections.ToDictionary(c => c.Id);
        var keep = _openCollection?.Id;
        _updating = true;
        CollectionList.ItemsSource = matched.Select(m => byId[m.Id]).ToList();
        if (keep != null) CollectionList.SelectedItem = ((IEnumerable<CollectionVm>)CollectionList.ItemsSource).FirstOrDefault(c => c.Id == keep);
        _updating = false;
        if (CollectionList.SelectedItem == null && matched.Count > 0 && string.IsNullOrWhiteSpace(LabelSearch.Text) && _section == Section.Albums)
        { _updating = true; CollectionList.SelectedIndex = 0; _updating = false; _openCollection = CollectionList.SelectedItem as CollectionVm; }
        bool has = CollectionList.SelectedItem is CollectionVm;
        RenameBtn.IsEnabled = has; DeleteBtn.IsEnabled = has;
        if (!has) _openCollection = null;
        _ = ShowCollectionPhotos(matched.Count);
    }

    private void LabelSearch_Changed(object s, TextChangedEventArgs e) { if (_inited) ApplyLabelSearch(); }
    private void LabelKind_Checked(object s, RoutedEventArgs e) { if (!_inited) return; _labelKind = (string?)((RadioButton)s).Tag; ApplyLabelSearch(); }

    private void Collection_Selected(object s, SelectionChangedEventArgs e)
    {
        if (_updating || !_inited) return;
        _openCollection = CollectionList.SelectedItem as CollectionVm;
        RenameBtn.IsEnabled = DeleteBtn.IsEnabled = _openCollection != null;
        _ = ShowCollectionPhotos(CollectionList.Items.Count);
    }

    private async Task ShowCollectionPhotos(int matchedLists)
    {
        int v = ++_collVersion;
        List<CollectionVm> lists = _openCollection != null ? new() { _openCollection } : !string.IsNullOrWhiteSpace(LabelSearch.Text) ? CollectionList.Items.Cast<CollectionVm>().ToList() : new();
        RemoveFromBtn.Visibility = _openCollection != null ? Visibility.Visible : Visibility.Collapsed;
        if (lists.Count == 0)
        {
            CollTitle.Text = _allCollections.Count == 0 ? "No albums yet" : "Pick an album or label";
            CollSub.Text = _allCollections.Count == 0 ? "An album is a list you build by hand. Photos stay where they are; the list only remembers which ones belong together." : !string.IsNullOrWhiteSpace(LabelSearch.Text) ? "Nothing matches that search." : "Choose one on the left to see its photos, or type in the search box to look across all names.";
            SetEmpty(CollEmpty, "", _allCollections.Count == 0 ? "Make your first album" : "Nothing to show yet", _allCollections.Count == 0 ? "Create an album, then tick photos in Browse and use Add to... in the bar at the bottom. Nobody is recognised and nothing is guessed: you decide what goes where." : "Select a list on the left.",
                _allCollections.Count == 0 ? new (string, bool, Action)[] { ("New album", true, () => NewAlbum_Click(this, new RoutedEventArgs())) } : Array.Empty<(string, bool, Action)>());
            CollEmpty.Visibility = Visibility.Visible; CollGrid.Visibility = Visibility.Collapsed; CollGrid.SetItems(Array.Empty<PhotoCard>()); return;
        }
        var paths = await Task.Run(() => lists.SelectMany(l => Svc.Store.CollectionPaths(l.Id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var existing = await Task.Run(() => paths.Where(System.IO.File.Exists).ToList());
        if (v != _collVersion) return;
        int missing = paths.Count - existing.Count;
        if (_openCollection != null)
        {
            CollTitle.Text = _openCollection.Name;
            CollSub.Text = $"{_openCollection.KindText}  -  {existing.Count:N0} photos" + (missing > 0 ? $"  -  {missing:N0} no longer on disk" : "") + ". Photos are never moved; this list only remembers their place.";
        }
        else { CollTitle.Text = $"Photos in {lists.Count:N0} matching list" + (lists.Count == 1 ? "" : "s"); CollSub.Text = $"{existing.Count:N0} photos from lists matching \"{LabelSearch.Text.Trim()}\"."; }
        _collCards = existing.Select(p => new PhotoCard(p, "")).ToList();
        if (_collCards.Count == 0) { SetEmpty(CollEmpty, "", "This list is empty", "In Browse, tick photos and use Add to... in the bar at the bottom."); CollEmpty.Visibility = Visibility.Visible; CollGrid.Visibility = Visibility.Collapsed; CollGrid.SetItems(Array.Empty<PhotoCard>()); }
        else { CollEmpty.Visibility = Visibility.Collapsed; CollGrid.Visibility = Visibility.Visible; CollGrid.SetItems(_collCards); }
    }

    private void NewAlbum_Click(object s, RoutedEventArgs e)
    {
        if (Ask("Name of the new album") is not { } n) return;
        var id = Svc.Store.CreateCollection("album", n); _openCollection = null; RefreshCollections();
        CollectionList.SelectedItem = ((IEnumerable<CollectionVm>?)CollectionList.ItemsSource)?.FirstOrDefault(c => c.Id == id);
    }
    private void NewLabel_Click(object s, RoutedEventArgs e)
    {
        if (!Svc.Settings.PeopleFeaturesEnabled) return;
        if (Ask("A name or label you choose (it is only text; DupScout does not recognise anyone)") is not { } n) return;
        var id = Svc.Store.CreateCollection("person", n); _openCollection = null; RefreshCollections();
        CollectionList.SelectedItem = ((IEnumerable<CollectionVm>?)CollectionList.ItemsSource)?.FirstOrDefault(c => c.Id == id);
    }
    private void RenameCollection_Click(object s, RoutedEventArgs e)
    {
        if (CollectionList.SelectedItem is CollectionVm c && Ask("New name", c.Name) is { } n) { Svc.Store.RenameCollection(c.Id, n); _openCollection = null; RefreshCollections(); }
    }
    private void DeleteCollection_Click(object s, RoutedEventArgs e)
    {
        if (CollectionList.SelectedItem is CollectionVm c && Dialogs.Confirm("Delete this list?", $"\"{c.Name}\" will be removed. Your photos are not touched; only this list is deleted."))
        { Svc.Store.DeleteCollection(c.Id); _openCollection = null; RefreshCollections(); }
    }
    private void RemoveFrom_Click(object s, RoutedEventArgs e) => RemoveSelectedFromOpen();
    private void RemoveSelectedFromOpen()
    {
        if (_openCollection == null) return;
        var sel = _sel.Paths.ToList(); if (sel.Count == 0) { Dialogs.Info("Select photos first", "Click the photos to remove (they get a blue frame), then press the button. The photos themselves stay where they are."); return; }
        Svc.Store.RemoveFromCollection(_openCollection.Id, sel); _sel.Clear(); RefreshCollections();
    }
}
