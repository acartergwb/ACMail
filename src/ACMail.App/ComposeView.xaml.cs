using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ACMail.Core;
using Microsoft.Win32;

namespace ACMail.App;

/// <summary>Where a message is written: small under the message it answers, or filling the pane for a new one.</summary>
public partial class ComposeView : UserControl
{
    private readonly OutgoingMail _start;
    private readonly List<OutgoingFile> _files;
    private readonly DispatcherTimer _pause = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _warnedNoSubject;

    public event Action? SendRequested, DiscardRequested;
    /// <summary>Raised a moment after typing stops.</summary>
    public event Action? Paused;

    public ComposeView(OutgoingMail start, bool isReply, Func<string, IReadOnlyList<Person>> suggest, Func<IReadOnlyList<string>, IReadOnlyList<string>> named, IReadOnlyList<string> ourDomains)
    {
        InitializeComponent();
        _start = start;
        _files = [.. start.Files ?? []];
        foreach (var (box, people, name) in new[] { (To, start.To, "To"), (Cc, start.Cc, "Cc"), (Bcc, start.Bcc, "Bcc") })
        {
            box.Suggest = suggest;
            box.Named = named;
            box.OurDomains = ourDomains;
            box.SetName(name);
            box.Set(people);
            box.Changed += OnChanged;
        }
        SubjectBox.Text = start.Subject;
        Body.Text = start.Body;
        if (isReply)
        {
            SubjectLine.Visibility = Visibility.Collapsed;
            Height = 350;
            Frame.SetResourceReference(Border.BackgroundProperty, "Surface");
            Frame.BorderThickness = new Thickness(0, 2, 0, 0);
            Frame.SetResourceReference(Border.BorderBrushProperty, "Accent");
        }
        ShowMorePeople(start.Cc.Count + start.Bcc.Count > 0);
        ShowFiles();
        ShowNote();
        _pause.Tick += (_, _) => { _pause.Stop(); Paused?.Invoke(); };
        Unloaded += (_, _) => _pause.Stop();
        Loaded += (_, _) => { if (start.To.Count == 0) To.FocusTyping(); else { Body.Focus(); Body.CaretIndex = 0; } };
        // Filling in the fields above counted as typing.
        IsChanged = false;
        _pause.Stop();
    }

    public bool IsChanged { get; private set; }
    public bool CheckSpelling { set => SubjectBox.SpellCheck.IsEnabled = Body.SpellCheck.IsEnabled = value; }
    public IReadOnlyList<string> Outside => [.. To.Outside, .. Cc.Outside, .. Bcc.Outside];

    public OutgoingMail Current => _start with { To = [.. To.People], Cc = [.. Cc.People], Bcc = [.. Bcc.People], Subject = SubjectBox.Text.Trim(), Body = Body.Text.Replace("\r\n", "\n"), Files = [.. _files] };

    public void Commit() { To.Commit(); Cc.Commit(); Bcc.Commit(); }

    /// <summary>Swaps the signature under what has been written, if it is still there.</summary>
    public void ReplaceSignature(string old, string signature)
    {
        var text = Body.Text.Replace("\r\n", "\n").TrimEnd();
        if (old != "" && text.EndsWith(old, StringComparison.Ordinal)) text = text[..^old.Length].TrimEnd('\n');
        Body.Text = signature == "" ? text : text + "\n\n" + signature;
    }

    private void OnChanged()
    {
        IsChanged = true;
        _warnedNoSubject = false;
        ShowNote();
        _pause.Stop();
        _pause.Start();
    }

    private void OnText(object sender, TextChangedEventArgs e) { if (IsInitialized && Note != null) OnChanged(); }

    public void Warn(string text) => Say(text, "Warn");

    private void ShowNote() => Say(To.HasOutside || Cc.HasOutside || Bcc.HasOutside ? "This goes outside the company." : _start.Quoted != "" ? "The original message is included below yours." : "", "Second");

    private void Say(string text, string color)
    {
        Note.Text = text;
        Note.SetResourceReference(ForegroundProperty, color);
    }

    private void ShowMorePeople(bool show)
    {
        CcLine.Visibility = BccLine.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MorePeople.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A click anywhere on a line of people goes to where the typing is.</summary>
    private void OnLine(object sender, MouseButtonEventArgs e)
    {
        var line = (FrameworkElement)sender;
        (line == ToLine ? To : line == CcLine ? Cc : Bcc).FocusTyping();
        e.Handled = true;
    }

    private void OnMorePeople(object sender, RoutedEventArgs e) { ShowMorePeople(true); Cc.FocusTyping(); }

    private void OnSend(object sender, RoutedEventArgs e) => TrySend();

    private void TrySend()
    {
        Commit();
        var unfinished = new[] { To, Cc, Bcc }.FirstOrDefault(b => b.Unfinished != "");
        if (unfinished != null) { Say($"\"{unfinished.Unfinished}\" isn't an email address.", "Bad"); unfinished.FocusTyping(); return; }
        if (To.People.Count + Cc.People.Count + Bcc.People.Count == 0) { Say("Add someone to send this to.", "Bad"); To.FocusTyping(); return; }
        if (SubjectBox.Text.Trim() == "" && !_warnedNoSubject) { _warnedNoSubject = true; Say("There is no subject. Press Send again to send it anyway.", "Warn"); SubjectBox.Focus(); return; }
        SendRequested?.Invoke();
    }

    private void OnDiscard(object sender, RoutedEventArgs e) => DiscardRequested?.Invoke();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        TrySend();
    }

    private void OnAttach(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Attach files" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) AddFiles(dialog.FileNames);
    }

    /// <summary>Asked before the text boxes are, since they turn files away. Dragged text is still theirs.</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        (e.Effects, e.Handled, DropHint.Visibility) = (DragDropEffects.Copy, true, Visibility.Visible);
    }

    /// <summary>Also raised on the way from one part of this to another.</summary>
    private void OnDragLeave(object sender, DragEventArgs e)
    {
        if (!new Rect(RenderSize).Contains(e.GetPosition(this))) DropHint.Visibility = Visibility.Collapsed;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        AddFiles(paths.Where(File.Exists));
        if (paths.Any(Directory.Exists)) Say("A folder can't be attached. Zip it first, or drop the files in it.", "Warn");
    }

    private void AddFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                if (_files.Sum(f => (long)f.Content.Length) + new FileInfo(path).Length > OutgoingMail.MaxFiles) { Say($"{Path.GetFileName(path)} doesn't fit. Files can be 20 MB together.", "Bad"); return; }
                _files.Add(new OutgoingFile(Path.GetFileName(path), File.ReadAllBytes(path)));
                OnChanged();
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Say($"{Path.GetFileName(path)} could not be read. {problem.Message}", "Bad"); }
        }
        ShowFiles();
    }

    private void OnRemoveFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OutgoingFile file }) return;
        _files.Remove(file);
        OnChanged();
        ShowFiles();
    }

    private void ShowFiles() => FileList.ItemsSource = _files.ToList();
}
