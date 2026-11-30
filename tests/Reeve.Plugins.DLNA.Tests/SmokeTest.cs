using AwesomeAssertions;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class SmokeTest
{
    [Fact]
    public void Factory_exposes_dlna_type_and_http_permission()
    {
        var f = new DlnaPluginFactory();
        f.PluginTypeId.Should().Be("dlna");
        f.RequestedPermissions.Should().ContainSingle().Which.Should().Be("http.outbound");
    }
}
