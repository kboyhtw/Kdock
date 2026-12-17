using Kdock.App;
using Xunit;

namespace Lookit.App.Tests;

public sealed class RemoteFileEntryTests
{
    [Fact]
    public void PhoneRootShowsTheNameTheDeviceSentInTheFourthField()
    {
        RemoteFileEntry e = RemoteFileEntry.Parse("/storage/emulated/0/Android/media/app/Lookit\t0\t0\tLookit", true);
        Assert.Equal("Lookit", e.Name);
        Assert.Equal("/storage/emulated/0/Android/media/app/Lookit", e.Path);
        RemoteFileEntry card = RemoteFileEntry.Parse("/storage/1234-ABCD\t0\t0\tSD card", true);
        Assert.Equal("SD card", card.Name);
    }

    [Fact]
    public void PlainEntriesStillTakeTheNameFromThePath()
    {
        Assert.Equal("notes.txt", RemoteFileEntry.Parse("C:\\a\\notes.txt\t12\t0", false).Name);
        Assert.Equal("a", RemoteFileEntry.Parse("C:\\a", true).Name);
        Assert.Equal("C:", RemoteFileEntry.Parse("C:\\", true).Name);
    }
}
