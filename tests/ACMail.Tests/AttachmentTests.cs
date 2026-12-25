using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class AttachmentTests
{
    [Theory]
    [InlineData("Invoice.PDF", FileKind.Pdf, true)]
    [InlineData("stock.xlsx", FileKind.Sheet, true)]
    [InlineData("stock.xls", FileKind.Sheet, true)]
    [InlineData("stock.csv", FileKind.Sheet, true)]
    [InlineData("photo.jpg", FileKind.Picture, true)]
    // Made to hold macros or scripts.
    [InlineData("stock.xlsm", FileKind.Sheet, false)]
    [InlineData("logo.svg", FileKind.Picture, false)]
    [InlineData("plan.docx", FileKind.Document, false)]
    [InlineData("all.zip", FileKind.Archive, false)]
    [InlineData("setup.exe", FileKind.Other, false)]
    [InlineData("page.html", FileKind.Other, false)]
    [InlineData("invoice.pdf.exe", FileKind.Other, false)]
    [InlineData("invoice.exe .", FileKind.Other, false)]
    [InlineData("invoice\u202Efdp.exe", FileKind.Other, false)]
    [InlineData("invoice.pdf/run.js", FileKind.Other, false)]
    [InlineData("noname", FileKind.Other, false)]
    public void Only_safe_kinds_can_be_opened(string name, FileKind kind, bool opens) => Assert.Equal((kind, opens), (Attachment.Kind(name), Attachment.CanOpen(name)));

    [Fact]
    public void A_file_that_is_not_what_it_says_is_noticed()
    {
        Assert.True(Attachment.IsWhatItSays("a.pdf", "%PDF-1.7 x"u8));
        Assert.True(Attachment.IsWhatItSays("a.xlsx", "PK\x03\x04 x"u8));
        Assert.True(Attachment.IsWhatItSays("a.csv", "Item,Qty\n1,2"u8));
        Assert.True(Attachment.IsWhatItSays("a.jpg", [0xFF, 0xD8, 0xFF, 0xE0]));
        foreach (var name in new[] { "a.pdf", "a.xlsx", "a.xls", "a.csv", "a.png", "a.jpg", "a.gif", "a.bmp", "a.tif", "a.webp", "a.exe" })
            Assert.False(Attachment.IsWhatItSays(name, "MZ\0\0 a program"u8));
        Assert.False(Attachment.IsWhatItSays("a.png", ""u8));
    }

    [Fact]
    public void An_opened_copy_is_marked_read_only_and_removed_later()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"acmail-test-{Guid.NewGuid():N}");
        var data = new DataFolder(folder);
        try
        {
            var path = data.SaveToOpen("..\\" + new string('a', 300) + ".pdf", "x"u8.ToArray());
            Assert.StartsWith(folder, path);
            Assert.EndsWith(".pdf", path);
            Assert.Contains("ZoneId=3", File.ReadAllText(path + ":Zone.Identifier"));
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            var second = data.SaveToOpen("b.pdf", "x"u8.ToArray());
            Assert.True(File.Exists(path));
            data.RemoveOpened();
            Assert.False(File.Exists(path) || File.Exists(second));
        }
        finally { data.RemoveOpened(); Directory.Delete(folder, true); }
    }
}
