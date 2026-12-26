using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ACMail.Core;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>A time that can be typed, or picked from every half hour.</summary>
public sealed class TimeBox : Border
{
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(30);
    private readonly TextBox _typed = new() { Style = (Style)Application.Current.FindResource("Bare"), Padding = new Thickness(10, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _list = new() { Background = System.Windows.Media.Brushes.Transparent, BorderThickness = default, MaxHeight = 230, Width = 130, ItemContainerStyle = (Style)Application.Current.FindResource("Row") };
    private readonly Popup _popup = new() { StaysOpen = false, AllowsTransparency = true, VerticalOffset = 4 };
    private TimeSpan _time;

    /// <summary>The person chose another time.</summary>
    public event Action? Changed;

    public TimeBox()
    {
        (Height, CornerRadius, BorderThickness) = (38, new CornerRadius(8), new Thickness(1));
        SetResourceReference(BackgroundProperty, "Back");
        ShowProblem(false);
        var open = new Button { Content = Sign("Down", 14), Style = (Style)Application.Current.FindResource("IconOnly"), Width = 28, Height = 28, Margin = new Thickness(0, 0, 3, 0), Focusable = false }.Named("Pick a time");
        DockPanel.SetDock(open, Dock.Right);
        Child = new DockPanel { Children = { open, _typed, _popup } };
        _popup.PlacementTarget = this;
        _popup.Child = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4), Child = _list }.Colored(BackgroundProperty, "Surface").Colored(BorderBrushProperty, "Line");
        for (var time = TimeSpan.Zero; time < TimeSpan.FromDays(1); time += Step) _list.Items.Add(new ListBoxItem { Tag = time, Content = Words(Say(time), size: 14) }.Named(Say(time)));
        open.Click += (_, _) => Open();
        _list.PreviewMouseLeftButtonUp += (_, e) => { if (ItemsControl.ContainerFromElement(_list, (DependencyObject)e.OriginalSource) is ListBoxItem item) Pick(item); };
        _list.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && _list.SelectedItem is ListBoxItem item) { e.Handled = true; Pick(item); } };
        _typed.LostKeyboardFocus += (_, _) => Commit();
        _typed.GotKeyboardFocus += (_, _) => _typed.SelectAll();
        _typed.PreviewKeyDown += (_, e) => { if (e.Key == Key.Down) { e.Handled = true; Open(); } };
    }

    /// <summary>What the box is for, for people who hear it instead of seeing it.</summary>
    public string Label { set { _typed.Named(value); _typed.Uid = value; } }

    public TimeSpan Time { get => _time; set { _time = value; _typed.Text = Say(value); ShowProblem(false); } }

    private static string Say(TimeSpan time) => DateTime.Today.Add(time).ToString("t");

    public void ShowProblem(bool problem) => SetResourceReference(BorderBrushProperty, problem ? "Bad" : "Line");

    /// <summary>Takes over what was typed. False when it isn't a time.</summary>
    public bool Commit()
    {
        if (_typed.Text == Say(_time)) return true;
        if (Agenda.Time(_typed.Text) is not { } time) { ShowProblem(true); return false; }
        Time = time;
        Changed?.Invoke();
        return true;
    }

    private void Open()
    {
        Commit();
        _popup.IsOpen = true;
        var near = _list.Items.Cast<ListBoxItem>().LastOrDefault(i => (TimeSpan)i.Tag <= _time);
        _list.SelectedItem = near;
        if (near == null) return;
        _list.UpdateLayout();
        _list.ScrollIntoView(near);
        near.Focus();
    }

    private void Pick(ListBoxItem item)
    {
        _popup.IsOpen = false;
        Time = (TimeSpan)item.Tag;
        _typed.Focus();
        Changed?.Invoke();
    }
}
