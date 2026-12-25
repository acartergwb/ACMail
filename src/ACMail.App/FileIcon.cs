using System.Windows;
using System.Windows.Media;
using ACMail.Core;

namespace ACMail.App;

/// <summary>The icon for a kind of file, worked out from the file's name.</summary>
public sealed class FileIcon : Icon
{
    public static readonly DependencyProperty FileProperty = DependencyProperty.Register(nameof(File), typeof(string), typeof(FileIcon), new FrameworkPropertyMetadata("", (icon, _) => ((FileIcon)icon).Show()));

    public FileIcon() => (Width, Height) = (20, 20);

    public string File { get => (string)GetValue(FileProperty); set => SetValue(FileProperty, value); }

    private void Show()
    {
        var kind = Attachment.Kind(File ?? "");
        Data = (Geometry)Application.Current.FindResource("File" + kind);
        SetResourceReference(ForegroundProperty, kind switch
        {
            FileKind.Pdf => "Bad", FileKind.Sheet => "Accent", FileKind.Document or FileKind.Mail => "Blue",
            FileKind.Picture or FileKind.Video or FileKind.Sound => "Purple", FileKind.Slides or FileKind.Archive or FileKind.Calendar => "Orange", _ => "Second"
        });
    }
}
