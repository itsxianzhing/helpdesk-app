using Helpdesk.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Helpdesk.Api.Tests;

public sealed class FrontendOriginPolicyTests
{
    private static readonly FrontendOriginPolicy Policy =
        new(["https://frontend.example", "http://localhost:5173"]);

    [Fact]
    public void Allows_configured_origin_with_implicit_default_port()
    {
        var context = CreateContext("https://frontend.example:443");

        Assert.True(Policy.IsAllowed(context.Request));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://frontend.example:8443")]
    [InlineData("https://frontend.example/path")]
    [InlineData("not-an-origin")]
    public void Rejects_missing_malformed_or_untrusted_origin(string? origin)
    {
        var context = CreateContext(origin);

        Assert.False(Policy.IsAllowed(context.Request));
    }

    private static DefaultHttpContext CreateContext(string? origin)
    {
        var context = new DefaultHttpContext();

        if (origin is not null)
            context.Request.Headers.Origin = origin;

        return context;
    }
}
