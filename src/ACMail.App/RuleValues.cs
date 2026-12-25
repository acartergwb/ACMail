using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ACMail.Core;

namespace ACMail.App;

/// <summary>What a rule looks for: people, or words. Each one typed becomes a chip, and any one of them is enough.</summary>
internal sealed class RuleValues : Border
{
    private sealed record Found(string Name, string Address, string Value);

    private readonly Func<string, IReadOnlyList<Person>> _suggest;
    private readonly List<string> _values = [];
    private readonly WrapPanel _line = new();
    private readonly TextBox _typed;
    private readonly TextBlock _hint = new() { IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Popup _popup;
    private readonly ListBox _found;
    private bool _people, _wrong;

    public event Action? Changed;

    public RuleValues(Func<string, IReadOnlyList<Person>> suggest)
    {
        _suggest = suggest;
        (MinHeight, CornerRadius, BorderThickness, Padding) = (40, new CornerRadius(8), new Thickness(1), new Thickness(4, 2, 4, 2));
        SetResourceReference(BackgroundProperty, "Surface");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "Second");
        _typed = new TextBox { Style = (Style)Application.Current.FindResource("Bare"), Height = 30, MinWidth = 90, Padding = new Thickness(6, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        _typed.TextChanged += (_, _) => { ShowHint(); Suggest(); };
        _typed.PreviewKeyDown += OnKey;
        _typed.GotKeyboardFocus += (_, _) => ShowEdge();
        _typed.LostKeyboardFocus += (_, _) => { ShowEdge(); if (!_popup!.IsOpen) Commit(); };
        _found = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false, ItemContainerStyle = (Style)Application.Current.FindResource("Row"), ItemTemplate = (DataTemplate)Application.Current.FindResource("PersonRow") };
        AutomationProperties.SetName(_found, "Suggestions");
        _found.PreviewMouseLeftButtonUp += (_, _) => Pick();
        var box = new Border { Child = _found, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4), Width = 300 };
        box.SetResourceReference(BackgroundProperty, "Surface");
        box.SetResourceReference(BorderBrushProperty, "Line");
        _popup = new Popup { PlacementTarget = this, VerticalOffset = 4, StaysOpen = false, AllowsTransparency = true, Child = box };
        _line.Children.Add(new Grid { Margin = new Thickness(0, 2, 0, 2), Children = { _hint, _typed, _popup } });
        Child = _line;
        ShowEdge();
    }

    public IReadOnlyList<string> Values => [.. _values];

    public bool IsWrong { set { _wrong = value; ShowEdge(); } }

    public void Set(IEnumerable<string> values, bool people)
    {
        (_people, _typed.Text) = (people, "");
        _values.Clear();
        _values.AddRange(values);
        Draw();
    }

    public void FocusTyping() => _typed.Focus();
    public void CloseSuggestions() => _popup.IsOpen = false;

    /// <summary>Turns what is typed into chips. Several addresses can be pasted at once.</summary>
    public void Commit()
    {
        var text = _typed.Text.Trim();
        if (text == "") return;
        IReadOnlyList<string> found = !_people ? [text] : text[0] == '@' ? text.Contains('.') ? [text.ToLowerInvariant()] : []
            : OutgoingMail.Address(text) is { } one ? [one] : MessageParser.People(text.Replace(';', ',')) is { Count: > 0 } several ? several
            // A name on its own, such as a group's. Half an address would never match.
            : text.Contains('@') ? [] : [text];
        if (found.Count == 0) return;
        _typed.Text = "";
        Add(found);
    }

    private void Add(IEnumerable<string> values)
    {
        foreach (var value in values)
            if (!_values.Any(v => Same(v) == Same(value))) _values.Add(value);
        Draw();
        Changed?.Invoke();
    }

    private string Same(string value) => _people ? OutgoingMail.BareAddress(value) : value.ToLowerInvariant();

    private void Draw()
    {
        while (_line.Children.Count > 1) _line.Children.RemoveAt(0);
        foreach (var value in _values)
        {
            var name = !_people ? value : value[0] == '@' ? "Anyone at " + value[1..] : MessageParser.DisplayName(value);
            var text = new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0), MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis };
            var remove = new Button { Style = (Style)Application.Current.FindResource("IconOnly"), Width = 24, Height = 24, Margin = new Thickness(1, 0, 3, 0), IsTabStop = false, Content = new Icon { Data = (Geometry)Application.Current.FindResource("IconClose"), Width = 10, Height = 10 } };
            AutomationProperties.SetName(remove, "Remove " + name);
            remove.Click += (_, _) => { _values.Remove(value); Draw(); Changed?.Invoke(); _typed.Focus(); };
            var chip = new Border { CornerRadius = new CornerRadius(15), Height = 30, Margin = new Thickness(0, 2, 5, 2), ToolTip = _people ? value : null, Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { text, remove } } };
            chip.SetResourceReference(BackgroundProperty, _people ? "AccentBack" : "Raised");
            if (_line.Children.Count > 1) _line.Children.Insert(_line.Children.Count - 1, new TextBlock { Text = "or", Style = (Style)Application.Current.FindResource("Quiet"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            _line.Children.Insert(_line.Children.Count - 1, chip);
        }
        ShowHint();
    }

    private void ShowHint()
    {
        var hint = _values.Count > 0 ? "or..." : _people ? "Name, address, or @company.com" : "Words to look for";
        (_hint.Text, _hint.Visibility, _typed.MinWidth) = (hint, _typed.Text == "" ? Visibility.Visible : Visibility.Hidden, _values.Count > 0 ? 70 : 220);
        AutomationProperties.SetName(_typed, hint);
    }

    private void ShowEdge() => SetResourceReference(BorderBrushProperty, _wrong ? "Bad" : _typed.IsKeyboardFocused ? "Accent" : "Line");

    private void Suggest()
    {
        var text = _typed.Text.Trim();
        var people = !_people || text.Length < 2 || text[0] == '@' ? [] : _suggest(text);
        var found = people.Select(p => new Found(p.Name, p.Address, OutgoingMail.Address($"\"{p.Name.Replace("\"", "")}\" <{p.Address}>") is { } full && !p.Name.Contains('@') ? full : p.Address)).ToList();
        found.AddRange(people.Select(p => p.Address.Split('@')[^1]).Distinct().Take(2).Select(d => new Found("Anyone at " + d, "Every address that ends in @" + d, "@" + d)));
        _found.ItemsSource = found.Where(f => !_values.Any(v => Same(v) == Same(f.Value))).ToList();
        _found.SelectedIndex = 0;
        _popup.IsOpen = _found.Items.Count > 0 && _typed.IsKeyboardFocused;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up && _popup.IsOpen)
        {
            _found.SelectedIndex = Math.Clamp(_found.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _found.Items.Count - 1);
            _found.ScrollIntoView(_found.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _popup.IsOpen) { _popup.IsOpen = false; e.Handled = true; }
        else if (e.Key is Key.Enter or Key.Tab && _typed.Text.Trim() != "" && Keyboard.Modifiers == ModifierKeys.None)
        {
            // A finished address wins over a suggestion that only starts the same way.
            if (_popup.IsOpen && OutgoingMail.Address(_typed.Text) == null) Pick(); else Commit();
            e.Handled = true;
        }
        else if (e.Key == Key.Back && _typed.Text == "" && _values.Count > 0) { _values.RemoveAt(_values.Count - 1); Draw(); Changed?.Invoke(); e.Handled = true; }
    }

    private void Pick()
    {
        _popup.IsOpen = false;
        if (_found.SelectedItem is not Found found) return;
        _typed.Text = "";
        Add([found.Value]);
        _typed.Focus();
    }
}
