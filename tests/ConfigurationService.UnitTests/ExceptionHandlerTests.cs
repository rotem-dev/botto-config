using System.Text.Json.Nodes;
using ConfigurationService.Api;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ConfigurationService.UnitTests;

/// <summary>The last-resort exception handler: only a real 400 BadHttpRequestException is invalid_parameter; 413/408 keep their status.</summary>
public sealed class ExceptionHandlerTests
{
    private static async Task<(int Status, string Body)> Run(Exception error, bool started = false)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Features.Set<IExceptionHandlerFeature>(new Feature(error));
        ctx.Response.Body = new MemoryStream();
        if (started) ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(new StartedResponse());
        await ServiceRegistration.WriteExceptionProblemAsync(ctx);
        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    private sealed class StartedResponse : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class Feature(Exception e) : IExceptionHandlerFeature
    {
        public Exception Error { get; } = e;
        public string Path { get; } = "/";
        public Endpoint? Endpoint => null;
        public Microsoft.AspNetCore.Routing.RouteValueDictionary? RouteValues => null;
    }

    [Fact]
    public async Task Bad_request_400_is_invalid_parameter()
    {
        var (status, body) = await Run(new BadHttpRequestException("secret-value", 400));
        Assert.Equal(400, status);
        Assert.Equal("invalid_parameter", (string)JsonNode.Parse(body)!["errors"]![0]!["code"]!);
        Assert.DoesNotContain("secret-value", body);
    }

    [Theory]
    [InlineData(413)]
    [InlineData(408)]
    public async Task Other_bad_request_statuses_are_preserved(int code)
    {
        var (status, body) = await Run(new BadHttpRequestException("x", code));
        Assert.Equal(code, status);
        Assert.Equal(code, (int)JsonNode.Parse(body)!["status"]!);
        Assert.DoesNotContain("invalid_parameter", body);
    }

    [Fact]
    public async Task Nothing_is_written_once_the_response_started()
    {
        var (_, body) = await Run(new BadHttpRequestException("x", 413), started: true);
        Assert.Equal("", body);
    }
}
