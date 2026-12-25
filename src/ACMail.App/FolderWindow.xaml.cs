using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ACMail.Core;

namespace ACMail.App;

/// <summary>What the rules part of the window needs to know.</summary>
/// <param name="Now">The rules the folder has. Null when it has none.</param>
/// <param name="Above">Folders that come first when a message matches both.</param>
public sealed record RulesContext(FolderRules? Now, Func<string, IReadOnlyList<Person>> Suggest, Func<IReadOnlyList<InboxMail>> Inbox, IReadOnlyList<(string Name, FolderRules Rules)> Above);

/// <param name="Rules">Null when they weren't on show.</param>
/// <param name="Move">Mail in the inbox to move as well.</param>
public sealed record FolderChoice(string Name, FolderRules? Rules, IReadOnlyList<InboxMail> Move);

/// <param name="AboutName">Shown at the name, instead of over the buttons.</param>
public sealed record SaveProblem(string Text, bool AboutName = true);

/// <summary>Makes or changes a folder: only its name, or its rules too.</summary>
public partial class FolderWindow : Window
{
    private const double RulesHeight = 238, MatchesHeight = 108, ShortWindow = 660, NarrowWindow = 620;
    private readonly Func<FolderChoice, Task<SaveProblem?>> _save;
    private readonly RulesContext? _context;
    private readonly DispatcherTimer _pause = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private IReadOnlyList<InboxMail>? _inbox;
    private IReadOnlyList<InboxMail> _matches = [];

    /// <param name="save">Does it, and returns what went wrong if it couldn't.</param>
    /// <param name="rules">Null when only the name is asked for.</param>
    public FolderWindow(Window owner, string heading, string button, string name, Func<FolderChoice, Task<SaveProblem?>> save, RulesContext? rules = null, bool showRules = false)
    {
        InitializeComponent();
        (_save, _context) = (save, rules);
        (Title, Heading.Text, SaveButton.Content, FolderName.Text) = (heading, heading, button, name);
        SaveButton.Width = button.Length > 8 ? 126 : 92;
        this.Cover(owner);
        AddRulesButton.Visibility = When(rules != null && !showRules);
        _pause.Tick += (_, _) => { _pause.Stop(); ShowMatches(); };
        Loaded += (_, _) => { if (showRules) ShowRules(); else { FolderName.Focus(); FolderName.SelectAll(); } };
        Closing += (_, e) => e.Cancel = !CancelButton.IsEnabled;
        Closed += (_, _) => _pause.Stop();
    }

    private bool HasRules => RulesPart.Visibility == Visibility.Visible;
    private IEnumerable<RuleRow> Lines => RuleRows.Children.Cast<RuleRow>();
    private FolderRules Rules => new(AllRules.IsChecked == true, MarkRead.IsChecked == true, Lines.Select(l => l.Rule).ToList());

    private static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        foreach (var line in Lines) line.Commit();
        if (HasRules && Lines.Where(l => !l.Rule.IsWhole).ToList() is { Count: > 0 } empty)
        {
            foreach (var line in empty) line.ShowEmpty();
            empty[0].BringIntoView();
            FitSoon();
            return;
        }
        ShowMatches();
        var choice = new FolderChoice(FolderName.Text.Trim(), HasRules ? Rules : null, HasRules && MoveToo.IsChecked == true ? _matches : []);
        Failed.Visibility = Visibility.Collapsed;
        Card.IsEnabled = CancelButton.IsEnabled = false;
        var problem = await _save(choice);
        Card.IsEnabled = CancelButton.IsEnabled = true;
        if (problem == null) { DialogResult = true; return; }
        if (problem.AboutName) { Say(problem.Text); FolderName.Focus(); }
        else
        {
            (FailedText.Text, Failed.Visibility) = (problem.Text, Visibility.Visible);
            await LoadInboxAsync();
        }
        FitSoon();
    }

    private void OnTyped(object sender, TextChangedEventArgs e) { if (Problem != null) Say(""); }

    private void Say(string problem)
    {
        Problem.Text = problem;
        Problem.MinHeight = HasRules ? 0 : 20;
        if (HasRules) Problem.Visibility = When(problem != "");
        NameEdge.SetResourceReference(Border.BorderBrushProperty, problem != "" ? "Bad" : HasRules ? "Line" : "Accent");
    }

    // ---- rules

    private void OnAddRules(object sender, RoutedEventArgs e) => ShowRules();

    private async void ShowRules()
    {
        if (_context == null) return;
        Card.MaxWidth = 690;
        AddRulesButton.Visibility = Visibility.Collapsed;
        RulesPart.Visibility = Visibility.Visible;
        if (ActualHeight < ShortWindow)
        {
            (Inside.Margin, Heading.Margin, HowLine.Margin) = (new Thickness(24, 14, 24, 10), new Thickness(0, 0, 0, 8), new Thickness(0, 10, 0, 8));
            (MatchBox.Margin, ReadLine.Margin) = (new Thickness(0, 8, 0, 0), new Thickness(0, 8, 0, 0));
            ReadHelp.Visibility = Visibility.Collapsed;
        }
        if (ActualWidth < NarrowWindow) Inside.Margin = new Thickness(16, Inside.Margin.Top, 16, Inside.Margin.Bottom);
        (Foot.BorderThickness, Foot.Padding) = (new Thickness(0, 1, 0, 0), new Thickness(Inside.Margin.Left, 12, Inside.Margin.Left, 14));
        Say("");
        var now = _context.Now;
        (now is { All: true } ? AllRules : AnyRule).IsChecked = true;
        MarkRead.IsChecked = now?.MarkRead == true;
        // For new rules only. Someone changing old ones may have left mail in the inbox on purpose.
        MoveToo.IsChecked = now == null;
        foreach (var rule in now?.Rules is { Count: > 0 } rules ? rules : [new Rule(RuleField.From, false, [])]) Add(rule);
        if (now == null) ((RuleRow)RuleRows.Children[0]).FocusTyping();
        FitSoon();
        await LoadInboxAsync();
    }

    private async Task LoadInboxAsync()
    {
        _inbox = await Task.Run(_context!.Inbox);
        ShowMatches();
    }

    private RuleRow Add(Rule rule)
    {
        var line = new RuleRow(rule, _context!.Suggest, ActualWidth < NarrowWindow);
        line.Changed += OnRuleChanged;
        line.Removed += () => { RuleRows.Children.Remove(line); OnRuleChanged(); };
        RuleRows.Children.Add(line);
        line.IsFirst = RuleRows.Children.Count == 1;
        return line;
    }

    private void OnRuleChanged()
    {
        Failed.Visibility = Visibility.Collapsed;
        if (RuleRows.Children.Count > 0) ((RuleRow)RuleRows.Children[0]).IsFirst = true;
        _pause.Stop();
        _pause.Start();
        FitSoon();
    }

    private void OnAddRule(object sender, RoutedEventArgs e)
    {
        var line = Add(new Rule(RuleField.From, false, []));
        OnRuleChanged();
        Dispatcher.InvokeAsync(() => { RulesScroll.ScrollToEnd(); line.FocusTyping(); }, DispatcherPriority.Background);
    }

    private void OnHow(object sender, RoutedEventArgs e) { if (IsLoaded) OnRuleChanged(); }

    private void OnRulesScrolled(object sender, ScrollChangedEventArgs e) { if (e.VerticalChange != 0) foreach (var line in Lines) line.CloseSuggestions(); }

    private void ShowMatches()
    {
        if (_inbox == null) return;
        var rules = Rules;
        MatchBox.Visibility = When(rules.Rules.Any(r => r.IsWhole));
        var answers = _inbox.Select(m => (Mail: m, Fits: rules.Matches(m))).ToList();
        _matches = answers.Where(a => a.Fits == true).Select(a => a.Mail).ToList();
        MatchList.ItemsSource = _matches;
        MatchText.Text = _matches.Count == 0 ? "Nothing in your inbox matches yet" : _matches.Count == 1 ? "1 message in your inbox matches" : $"{Number(_matches.Count)} messages in your inbox match";
        MatchList.Visibility = MoveToo.Visibility = MoveTooText.Visibility = When(_matches.Count > 0);
        var unknown = answers.Count(a => a.Fits == null);
        Unchecked.Visibility = When(unknown > 0);
        Unchecked.Text = $"{Number(unknown)} older {(unknown == 1 ? "message wasn't" : "messages weren't")} checked, because only recent mail is fully on this computer.";
        var above = _context!.Above.Select(f => (f.Name, Count: _matches.Count(m => f.Rules.Matches(m) == true))).Where(f => f.Count > 0).ToList();
        Overlap.Visibility = When(above.Count > 0);
        if (above.Count > 0)
        {
            var count = _matches.Count(m => _context.Above.Any(f => f.Rules.Matches(m) == true));
            OverlapText.Text = above.Count == 1 ? $"{Number(count)} also {(count == 1 ? "matches" : "match")} {above[0].Name}. New mail that matches both goes there, since it is higher in your list."
                : $"{Number(count)} also {(count == 1 ? "matches" : "match")} folders higher in your list, such as {above[0].Name}. New mail like that goes there.";
        }
        FitSoon();
    }

    private static string Number(int n) => n.ToString("N0", CultureInfo.CurrentCulture);

    private void FitSoon() => Dispatcher.InvokeAsync(Fit, DispatcherPriority.Loaded);

    /// <summary>The window never scrolls. When it would be too tall, the messages give up room first, and then the rules.</summary>
    private void Fit()
    {
        if (!HasRules) return;
        (RulesScroll.MaxHeight, MatchList.MaxHeight) = (RulesHeight, MatchesHeight);
        UpdateLayout();
        Card.Measure(new Size(ActualWidth, double.PositiveInfinity));
        var over = Card.DesiredSize.Height - ActualHeight;
        if (over <= 0) { InvalidateMeasure(); return; }
        var fromMatches = MatchList.Visibility == Visibility.Visible && MatchBox.Visibility == Visibility.Visible ? Math.Clamp(over, 0, Math.Max(0, MatchList.DesiredSize.Height - 24)) : 0;
        MatchList.MaxHeight = Math.Max(24, MatchList.DesiredSize.Height - fromMatches);
        RulesScroll.MaxHeight = Math.Max(58, RulesScroll.DesiredSize.Height - (over - fromMatches));
        InvalidateMeasure();
    }
}
