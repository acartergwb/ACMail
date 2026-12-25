using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ACMail.Core;

namespace ACMail.App;

/// <summary>A line of people: type a name or address, and each becomes a chip. Addresses outside the company are marked.</summary>
public partial class PeopleBox : UserControl
{
    private readonly List<string> _people = [];

    public PeopleBox() => InitializeComponent();

    public Func<string, IReadOnlyList<Person>> Suggest { get; set; } = _ => [];
    /// <summary>Gives names to people known by address only.</summary>
    public Func<IReadOnlyList<string>, IReadOnlyList<string>> Named { get; set; } = people => people;
    /// <summary>The mail domains of the company and of related ones.</summary>
    public IReadOnlyList<string> OurDomains { get; set; } = [];
    public event Action? Changed;

    public IReadOnlyList<string> People => _people;
    public IEnumerable<string> Outside => _people.Where(IsOutside);
    public bool HasOutside => Outside.Any();

    /// <summary>What is typed but isn't an address yet.</summary>
    public string Unfinished => Typed.Text.Trim();

    public void SetName(string name) => AutomationProperties.SetName(Typed, name);
    public void FocusTyping() => Typed.Focus();

    public void Set(IEnumerable<string> people)
    {
        _people.Clear();
        _people.AddRange(Named([.. people]));
        Draw();
    }

    /// <summary>Turns what is typed into people where it can. Several can be pasted at once.</summary>
    public void Commit()
    {
        if (Unfinished == "") return;
        var one = OutgoingMail.Address(Unfinished);
        IReadOnlyList<string> found = one != null ? [one] : MessageParser.People(Unfinished.Replace(';', ','));
        if (found.Count == 0) return;
        Typed.Text = "";
        Add(found);
    }

    private void Add(IEnumerable<string> people)
    {
        foreach (var person in Named([.. people]))
            if (!_people.Any(p => OutgoingMail.BareAddress(p) == OutgoingMail.BareAddress(person))) _people.Add(person);
        Draw();
        Changed?.Invoke();
    }

    private bool IsOutside(string person) => !OurDomains.Contains(OutgoingMail.BareAddress(person).Split('@')[^1], StringComparer.OrdinalIgnoreCase);

    private void Draw()
    {
        while (Line.Children.Count > 1) Line.Children.RemoveAt(0);
        foreach (var person in _people)
        {
            var outside = IsOutside(person);
            var name = MessageParser.DisplayName(person);
            var text = new TextBlock { Text = outside ? name + " (outside)" : name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 2, 0), MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
            text.SetResourceReference(TextBlock.ForegroundProperty, outside ? "Warn" : "Text");
            var remove = new Button { Style = (Style)FindResource("IconOnly"), Width = 26, Height = 26, Margin = new Thickness(0, 0, 3, 0), IsTabStop = false, Content = new Icon { Data = (System.Windows.Media.Geometry)FindResource("IconClose"), Width = 12, Height = 12 } };
            AutomationProperties.SetName(remove, "Remove " + name);
            remove.SetResourceReference(ForegroundProperty, outside ? "Warn" : "Text");
            remove.Click += (_, _) => { _people.Remove(person); Draw(); Changed?.Invoke(); Typed.Focus(); };
            var chip = new Border { CornerRadius = new CornerRadius(16), Height = 32, Margin = new Thickness(0, 2, 6, 2), ToolTip = OutgoingMail.BareAddress(person), Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { text, remove } } };
            chip.SetResourceReference(Border.BackgroundProperty, outside ? "WarnBack" : "AccentBack");
            Line.Children.Insert(Line.Children.Count - 1, chip);
        }
    }

    private void OnTyped(object sender, TextChangedEventArgs e)
    {
        Changed?.Invoke();
        var found = Unfinished.Length < 2 ? [] : Suggest(Unfinished).Where(p => !_people.Any(x => OutgoingMail.BareAddress(x) == p.Address)).ToList();
        Found.ItemsSource = found;
        Found.SelectedIndex = 0;
        Suggestions.IsOpen = found.Count > 0 && Typed.IsKeyboardFocused;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up && Suggestions.IsOpen)
        {
            Found.SelectedIndex = Math.Clamp(Found.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Found.Items.Count - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Suggestions.IsOpen) { Suggestions.IsOpen = false; e.Handled = true; }
        else if (e.Key is Key.Enter or Key.Tab or Key.OemComma or Key.OemSemicolon && Unfinished != "" && Keyboard.Modifiers == ModifierKeys.None)
        {
            // A finished address wins over a suggestion that only starts the same way.
            if (Suggestions.IsOpen && OutgoingMail.Address(Unfinished) == null) Pick(); else Commit();
            e.Handled = e.Key != Key.Tab || Unfinished != "";
            if (e.Key is Key.OemComma && Unfinished != "") e.Handled = false; // Part of a name such as "Ruiz, Dana".
        }
        else if (e.Key == Key.Back && Typed.Text == "" && _people.Count > 0) { _people.RemoveAt(_people.Count - 1); Draw(); Changed?.Invoke(); e.Handled = true; }
    }

    private void OnPick(object sender, MouseButtonEventArgs e) => Pick();

    private void Pick()
    {
        Suggestions.IsOpen = false;
        if (Found.SelectedItem is not Person person) return;
        Typed.Text = "";
        if (OutgoingMail.Address($"\"{person.Name.Replace("\"", "")}\" <{person.Address}>") is { } address) Add([person.Name.Contains('@') ? person.Address : address]);
        Typed.Focus();
    }

    private void OnLeave(object sender, KeyboardFocusChangedEventArgs e) { if (!Suggestions.IsOpen) Commit(); }
}
