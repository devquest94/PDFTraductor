using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using PDFTraductor.Api.Services;
using PDFTraductor.Tests.Fakes;

namespace PDFTraductor.Tests;

public class HealthEndpointTests : IClassFixture<HealthEndpointTests.Factory>
{
    private readonly Factory _factory;

    public HealthEndpointTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ReturnsOkWithShapeEvenWithoutKey()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();

        Assert.NotNull(body);
        Assert.True(body!.ContainsKey("status"));
        Assert.True(body.ContainsKey("pdfMathTranslate"));
        Assert.True(body.ContainsKey("miniMaxConfigured"));
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
        }
    }
}
