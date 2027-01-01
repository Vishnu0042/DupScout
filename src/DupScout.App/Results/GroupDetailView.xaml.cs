using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DupScout.App.Compare;
using DupScout.App.Controls;

namespace DupScout.App.Results;

/// <summary>
/// The decision view of one group. Keyboard: arrows move between the copies, Enter compares, Space ticks or unticks the focused copy
/// (never the keeper), Ctrl+A ticks all the others (never the keeper), PageUp / PageDown change group, Esc goes back.
/// </summary>
public partial class GroupDetailView : UserControl
{
    internal ResultsHubPage? Host { get; set; }
    private ResultsHubViewModel? Hub => DataContext as ResultsHubViewModel;
    private GroupDetailViewModel? Detail => Hub?.Detail;
    private GroupDetailViewModel? _watched;

    public GroupDetailView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Hook();
    }

    private void Hook()
    {
        if (Hub != null) Hub.PropertyChanged -= OnHubChanged;
        if (Hub != null) Hub.PropertyChanged += OnHubChanged;
        Watch();
    }

    private void OnHubChanged(object? s, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(ResultsHubViewModel.Detail)) Watch(); }

    private void Watch()
    {
        if (_watched != null) _watched.PropertyChanged -= OnDetailChanged;
        _watched = Detail;
        if (_watched != null) _watched.PropertyChanged += OnDetailChanged;
    }

    private void OnDetailChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GroupDetailViewModel.FocusedIndex)) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var card = Detail?.FocusedCard; if (card == null) return;
            if (ReferenceEquals(card, Detail!.Hero)) { HeroCard.BringIntoView(); return; }
            (OthersList.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    internal void FocusRoot() => Dispatcher.BeginInvoke(new Action(() =>
    {
        Scroller.ScrollToTop(); Root.Focus();
        // QA aid: DUPSCOUT_DETAIL_SCROLL=<px> scrolls the decision view after it opened (used for screenshots)
        if (double.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_DETAIL_SCROLL"), out var off) && off > 0)
            Dispatcher.BeginInvoke(new Action(() => Scroller.ScrollToVerticalOffset(off)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        // QA aid: DUPSCOUT_QA_TICK=1 ticks the other copies (what the "Select the others" button does); =move also opens the removal summary. Nothing is ever confirmed or moved automatically.
        var tick = Environment.GetEnvironmentVariable("DUPSCOUT_QA_TICK");
        if (tick is "1" or "move")
            Dispatcher.BeginInvoke(new Action(() =>
            {
                SelectOthers();
                if (tick == "move") Dispatcher.BeginInvoke(new Action(() => Host?.Move_Click(this, new RoutedEventArgs())), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }),System.Windows.Threading.DispatcherPriority.Background);

    private static MemberViewModel? CardOf(object sender) => (sender as FrameworkElement)?.DataContext as MemberViewModel;

    // ---------------- navigation ----------------
    private void Back_Click(object sender, RoutedEventArgs e) => Host?.CloseDetail();
    private async void Prev_Click(object sender, RoutedEventArgs e) { if (Hub != null) { await Hub.OpenNextAsync(-1); FocusRoot(); } }
    private async void Next_Click(object sender, RoutedEventArgs e) { if (Hub != null) { await Hub.OpenNextAsync(1); FocusRoot(); } }

    // ---------------- decisions: explicit clicks only ----------------
    private void Keep_Click(object sender, RoutedEventArgs e) { if (CardOf(sender) is { } m) Detail?.OverrideKeeper(m); }
    private void ResetChoice_Click(object sender, RoutedEventArgs e) => Detail?.ResetChoice();
    private void ShowMore_Click(object sender, RoutedEventArgs e) => Detail?.ShowMore();

    private void SelectOthers_Click(object sender, RoutedEventArgs e) => SelectOthers();
    private void ClearTicks_Click(object sender, RoutedEventArgs e) => Detail?.ClearSelectionHere();
    private void Move_Click(object sender, RoutedEventArgs e) => Host?.Move_Click(sender, e);

    private void SelectOthers()
    {
        var d = Detail; if (d == null) return;
        int n = d.SelectOthers();
        Hub?.ShowToast(n == 0 ? "There is no other copy to tick." : $"Ticked {n} cop{(n == 1 ? "y" : "ies")}. The copy you keep is not ticked, and nothing has been moved.");
    }

    // ---------------- per-copy actions ----------------
    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } m && !ShellActions.RevealInExplorer(m.FullPath)) Hub?.ShowToast("Could not open that location: the folder no longer exists.", true);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } m) Hub?.ShowToast(ShellActions.CopyText(m.FullPath) ? "Path copied to the clipboard." : "Could not access the clipboard.");
    }

    // ---------------- compare ----------------
    private void Compare_Click(object sender, RoutedEventArgs e) { if (CardOf(sender) is { } m) CompareWith(m); }

    private void CompareFirst_Click(object sender, RoutedEventArgs e)
    {
        var d = Detail; if (d == null) return;
        if (d.Others.FirstOrDefault() is { } m) CompareWith(m); else Hub?.ShowToast("This group has only one copy, so there is nothing to compare it with.", true);
    }

    private void CompareWith(MemberViewModel card)
    {
        var d = Detail; if (d?.Hero == null) return;
        var hero = d.Hero;
        var (a, b) = ReferenceEquals(card, hero) ? (hero, d.Others.FirstOrDefault()) : (hero, card);
        if (b == null) { Hub?.ShowToast("This group has only one copy, so there is nothing to compare it with.", true); return; }
        var w = new CompareWindow(d.Group, a.Member, b.Member, (keep, other) => d.ApplyCompareDecision(keep, other)) { Owner = Host?.OwnerWindow };
        w.ShowDialog();
    }

    // ---------------- keyboard ----------------
    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var d = Detail; if (d == null) return;
        bool inField = Keyboard.FocusedElement is TextBox or ComboBox;
        if (inField) return;
        bool onButton = Keyboard.FocusedElement is ButtonBase;
        switch (e.Key)
        {
            case Key.Left or Key.Up: d.MoveFocus(-1); e.Handled = true; Root.Focus(); break;
            case Key.Right or Key.Down: d.MoveFocus(1); e.Handled = true; Root.Focus(); break;
            case Key.Enter when !onButton: if (d.FocusedCard is { } fc) CompareWith(fc); e.Handled = true; break;
            case Key.Space when !onButton: if (d.FocusedCard is { } sc) d.ToggleSelect(sc); e.Handled = true; break;
            case Key.A when Keyboard.Modifiers == ModifierKeys.Control: SelectOthers(); e.Handled = true; break;   // never selects the keeper
            case Key.PageUp: Prev_Click(sender, e); e.Handled = true; break;
            case Key.PageDown: Next_Click(sender, e); e.Handled = true; break;
            case Key.Escape: Host?.CloseDetail(); e.Handled = true; break;
        }
    }
}
