using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ACMail.Core;

namespace ACMail.App;

/// <summary>One rule: what to look at, how, and for what.</summary>
internal sealed class RuleRow : Border
{
    private static readonly (RuleField Field, string Name)[] Fields = [(RuleField.From, "From"), (RuleField.To, "To or Cc"), (RuleField.Subject, "Subject"), (RuleField.Text, "Message text"), (RuleField.Files, "Attachments")];

    private readonly Button _field, _how;
    private readonly RuleValues _values;
    private readonly StackPanel _look;
    private readonly TextBlock _problem = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 5, 0, 0), Visibility = Visibility.Collapsed };
    private RuleField _which;
    private bool _not;

    public event Action? Changed, Removed;

    public RuleRow(Rule rule, Func<string, IReadOnlyList<Person>> suggest, bool narrow)
    {
        (_which, _not) = (rule.Field, rule.Not);
        Padding = new Thickness(0, 9, 0, 9);
        SetResourceReference(BorderBrushProperty, "Line");
        IsFirst = false;
        _field = DropDown("What to look at", 132, () => Fields.Select(f => (f.Name, f.Field == _which, (Action)(() => Look(f.Field)))));
        _how = DropDown("How to compare", 138, () => new[] { false, true }.Select(not => (How(_which, not), not == _not, (Action)(() => { _not = not; Show(); }))));
        _values = new RuleValues(suggest);
        _values.Set(rule.Values, IsPeople(_which));
        _values.Changed += () => { Clear(); Changed?.Invoke(); };
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Bad");
        AutomationProperties.SetLiveSetting(_problem, AutomationLiveSetting.Assertive);
        _look = new StackPanel { Children = { _values, _problem } };
        var remove = new Button { Style = (Style)Application.Current.FindResource("IconOnly"), Width = 30, Height = 40, ToolTip = "Remove this rule", Content = new Icon { Data = (Geometry)Application.Current.FindResource("IconClose"), Width = 12, Height = 12 }, VerticalAlignment = VerticalAlignment.Top };
        remove.SetResourceReference(Control.ForegroundProperty, "Second");
        AutomationProperties.SetName(remove, "Remove this rule");
        remove.Click += (_, _) => Removed?.Invoke();
        // In a narrow window the values get a line of their own.
        var line = new Grid();
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        foreach (var _ in Enumerable.Range(0, 2)) line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Put(_field, 0); Put(_how, 1); Put(remove, 3);
        _look.Margin = narrow ? new Thickness(0, 8, 4, 0) : new Thickness(0, 0, 4, 0);
        Put(_look, narrow ? 0 : 2);
        if (narrow) { Grid.SetRow(_look, 1); Grid.SetColumnSpan(_look, 4); }
        Child = line;
        Show();

        void Put(UIElement part, int column) { Grid.SetColumn(part, column); line.Children.Add(part); }
    }

    /// <summary>There is a line between two rules, so the first has none over it.</summary>
    public bool IsFirst { set => BorderThickness = new Thickness(0, value ? 0 : 1, 0, 0); }

    public Rule Rule => new(_which, _not, _which == RuleField.Files ? [] : _values.Values);

    public void Commit() => _values.Commit();
    public void FocusTyping() => _values.FocusTyping();
    public void CloseSuggestions() => _values.CloseSuggestions();

    public void ShowEmpty()
    {
        (_problem.Text, _problem.Visibility, _values.IsWrong) = ("Add something to look for, or remove this rule.", Visibility.Visible, true);
    }

    private void Clear() => (_problem.Visibility, _values.IsWrong) = (Visibility.Collapsed, false);

    private static bool IsPeople(RuleField field) => field is RuleField.From or RuleField.To;

    private static string How(RuleField field, bool not) => field switch
    {
        RuleField.From or RuleField.To => not ? "isn't" : "is",
        RuleField.Files => not ? "has none" : "has any",
        _ => not ? "doesn't contain" : "contains"
    };

    private void Look(RuleField field)
    {
        // An address is no use as a word to look for, nor the other way around.
        if (IsPeople(field) != IsPeople(_which)) _values.Set([], IsPeople(field));
        _which = field;
        Show();
    }

    private void Show()
    {
        Name(_field, Fields.First(f => f.Field == _which).Name);
        Name(_how, How(_which, _not));
        _look.Visibility = _which == RuleField.Files ? Visibility.Collapsed : Visibility.Visible;
        Clear();
        Changed?.Invoke();

        static void Name(Button button, string text) => ((TextBlock)((DockPanel)button.Content).Children[1]).Text = text;
    }

    private static Button DropDown(string name, double width, Func<IEnumerable<(string Text, bool Now, Action Chosen)>> choices)
    {
        var arrow = new Icon { Data = (Geometry)Application.Current.FindResource("IconDown"), Width = 13, Height = 13 };
        DockPanel.SetDock(arrow, Dock.Right);
        var button = new Button { Style = (Style)Application.Current.FindResource("Outlined"), Width = width, Height = 40, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new DockPanel { Width = width - 24, Children = { arrow, new TextBlock { VerticalAlignment = VerticalAlignment.Center } } } };
        button.SetResourceReference(BackgroundProperty, "Surface");
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => MainWindow.ShowMenu(button, (_, target) => new(0, target.Height + 4), choices().Select(c =>
        {
            var item = MainWindow.Item(c.Text, null, c.Chosen);
            (item.IsCheckable, item.IsChecked) = (true, c.Now);
            return (object)item;
        }).ToList());
        return button;
    }
}
