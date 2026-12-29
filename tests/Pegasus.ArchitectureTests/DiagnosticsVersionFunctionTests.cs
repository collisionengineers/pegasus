using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Pegasus.Core.ReleaseNotes;
using Pegasus.Worker;

namespace Pegasus.ArchitectureTests;

public sealed class DiagnosticsVersionFunctionTests
{
    [Fact]
    public async Task AnswersTheWorkerAssemblysVersionAndSourceShaLikeTheWebApp()
    {
        var response = await new DiagnosticsVersionFunction().RunAsync(new Request(new Context()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "application/json; charset=utf-8",
            Assert.Single(response.Headers.GetValues("Content-Type")));
        response.Body.Position = 0;
        using var answer = await JsonDocument.ParseAsync(response.Body);
        var build = ApplicationBuild.Of(typeof(DiagnosticsVersionFunction).Assembly);
        Assert.Equal(
            ["version", "sourceSha"],
            answer.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(build.Version, answer.RootElement.GetProperty("version").GetString());
        Assert.Equal(build.SourceSha, answer.RootElement.GetProperty("sourceSha").GetString());
        Assert.Matches("^[0-9a-f]{40}$", build.SourceSha);
    }

    private sealed class Context : FunctionContext
    {
        public override string InvocationId => "invocation";
        public override string FunctionId => "function";
        public override TraceContext TraceContext => throw new NotSupportedException();
        public override BindingContext BindingContext => throw new NotSupportedException();
        public override RetryContext RetryContext => throw new NotSupportedException();
        public override IServiceProvider InstanceServices { get; set; } = null!;
        public override FunctionDefinition FunctionDefinition => throw new NotSupportedException();
        public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();
        public override IInvocationFeatures Features => throw new NotSupportedException();
    }

    private sealed class Request(FunctionContext context) : HttpRequestData(context)
    {
        public override Stream Body => Stream.Null;
        public override HttpHeadersCollection Headers { get; } = new();
        public override IReadOnlyCollection<IHttpCookie> Cookies => [];
        public override Uri Url => new("https://worker.example.test/api/diagnostics/version");
        public override IEnumerable<ClaimsIdentity> Identities => [];
        public override string Method => "GET";
        public override HttpResponseData CreateResponse() => new Response(FunctionContext);
    }

    private sealed class Response(FunctionContext context) : HttpResponseData(context)
    {
        public override HttpStatusCode StatusCode { get; set; }
        public override HttpHeadersCollection Headers { get; set; } = new();
        public override Stream Body { get; set; } = new MemoryStream();
        public override HttpCookies Cookies => throw new NotSupportedException();
    }
}
