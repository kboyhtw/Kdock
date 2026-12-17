using Kdock.App;
using Xunit;

namespace Lookit.App.Tests;

public class RemotePathTests
{
    private static readonly string[] PhoneRoots = { "/storage/emulated/0", "/storage/emulated/0/Lookit" };

    [Fact]
    public void APhonePathShowsOnlyTheFileName()
    {
        RemoteFileEntry e = RemoteFileEntry.Parse("/storage/emulated/0/Documents/Photos (2).zip\t501000000\t0", folder: false);
        Assert.Equal("Photos (2).zip", e.Name);
        Assert.Equal("/storage/emulated/0/Documents/Photos (2).zip", e.Path);
        Assert.Equal("ZIP File", e.Type);
    }

    [Fact]
    public void APcPathStillShowsOnlyTheFileName()
    {
        Assert.Equal("a.txt", RemoteFileEntry.Parse(@"C:\Users\a.txt" + "\t5\t0", folder: false).Name);
        Assert.Equal("Phone storage", RemoteFileEntry.Parse("/storage/emulated/0\t0\t0\tPhone storage", folder: true).Name);
    }

    [Theory]
    [InlineData("/storage/emulated/0/Documents/Bills", "/storage/emulated/0/Documents")]
    [InlineData("/storage/emulated/0/Documents", "/storage/emulated/0")]
    [InlineData("/storage/emulated/0/Documents/", "/storage/emulated/0")]
    [InlineData("/storage/emulated/0", "")]
    [InlineData("/storage/emulated/0/Lookit", "")]
    [InlineData("/storage/1234-5678/DCIM", "")]
    [InlineData("", "")]
    public void UpOnAPhoneStaysInsideItsTopFolders(string path, string parent) =>
        Assert.Equal(parent, RemoteFileEntry.ParentOf(path, PhoneRoots));

    [Theory]
    [InlineData(@"C:\Users\me\Desktop", @"C:\Users\me")]
    [InlineData(@"C:\Users", @"C:\")]
    [InlineData(@"C:\", "")]
    public void UpOnAPcWorksAsBefore(string path, string parent) =>
        Assert.Equal(parent, RemoteFileEntry.ParentOf(path, new[] { @"C:\", @"D:\" }));
}
