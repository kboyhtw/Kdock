using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>A viewer with view-only access may still pick picture quality, never steer the mouse or keys.</summary>
public class PictureSettingTests
{
    [Theory]
    [InlineData("share:42,90,960,1,1")]
    [InlineData("pace:90")]
    [InlineData("scale:960")]
    [InlineData("<%42%>")]
    public void Picture_settings_count_as_settings(string payload)
        => Assert.True(AccessGate.IsPictureSetting(WirePacket.Text("remote:input", payload)));

    [Theory]
    [InlineData("M,1,1,mv")]
    [InlineData("K,65,down")]
    [InlineData("")]
    [InlineData("<%42")]
    public void Mouse_and_keys_are_not_settings(string payload)
        => Assert.False(AccessGate.IsPictureSetting(WirePacket.Text("remote:input", payload)));
}
