using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace VoiceReset.Tests;

/// <summary>
/// The host with telephony configured against placeholder Azure values. Nothing here reaches
/// Azure: these tests pin which requests the telephony routes refuse before any call is made.
/// </summary>
public sealed class TelephonyHostTests : IDisposable
{
    private const string Secret = "test-webhook-secret";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-tel-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public TelephonyHostTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.UseSetting("Store:Path", _dbPath);
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", "false");
            host.UseSetting("Voice:PublicBaseUrl", "https://voice.example.test");
            host.UseSetting("Voice:AcsConnectionString", "endpoint=https://placeholder.communication.azure.com/;accesskey=" + Convert.ToBase64String(new byte[32]));
            host.UseSetting("Voice:AcsResourceId", "00000000-0000-0000-0000-000000000000");
            host.UseSetting("Voice:EventGridSecret", Secret);
            host.UseSetting("Voice:VoiceLiveEndpoint", "https://placeholder.services.ai.azure.com");
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Health_shows_telephony_on()
    {
        Assert.Contains("\"telephony\":true", await _client.GetStringAsync("/healthz"));
    }

    [Fact]
    public async Task The_event_grid_handshake_is_answered_with_the_validation_code()
    {
        var response = await PostJsonAsync("/api/events/incoming-call", """
            [{"id":"1","eventType":"Microsoft.EventGrid.SubscriptionValidationEvent","data":{"validationCode":"abc-123"}}]
            """);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"validationResponse":"abc-123"}""", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-secret")]
    public async Task An_incoming_call_event_without_the_shared_secret_is_refused(string? presented)
    {
        var response = await PostJsonAsync("/api/events/incoming-call", """
            [{"id":"2","eventType":"Microsoft.Communication.IncomingCall","data":{"incomingCallContext":"ctx","correlationId":"corr-1"}}]
            """, presented);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("""[{"id":"1","eventType":"Microsoft.EventGrid.SubscriptionValidationEvent","data":{}}]""")]
    [InlineData("""[{"id":"1","eventType":"Microsoft.EventGrid.SubscriptionValidationEvent","data":{"validationCode":7}}]""")]
    [InlineData("""[1,"x",null]""")]
    [InlineData("""[{"id":7,"eventType":7,"data":7}]""")]
    [InlineData("""{"not":"an array"}""")]
    [InlineData("""[{"id":"1","eventType":"Microsoft.Commun""")]
    public async Task A_malformed_event_is_refused_without_a_server_error(string body)
    {
        var response = await PostJsonAsync("/api/events/incoming-call", body);

        Assert.True((int)response.StatusCode is 200 or 400, $"Answered {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task An_oversized_event_body_is_refused()
    {
        var response = await PostJsonAsync("/api/events/incoming-call", "[\"" + new string('a', 200_000) + "\"]");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Events_of_other_types_are_acknowledged_and_ignored()
    {
        var response = await PostJsonAsync("/api/events/incoming-call", """
            [{"id":"3","eventType":"Microsoft.Communication.RecordingFileStatusUpdated","data":{}}]
            """, Secret);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_callback_without_the_token_acs_signs_is_refused()
    {
        var response = await PostJsonAsync("/api/calls/callbacks/0123456789abcdef0123456789abcdef", "[]");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_audio_socket_without_the_token_acs_signs_is_refused()
    {
        var socket = _factory.Server.CreateWebSocketClient();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            socket.ConnectAsync(new Uri("wss://localhost/ws/audio/0123456789abcdef0123456789abcdef"), CancellationToken.None));

        Assert.Contains("401", failure.Message);
    }

    [Fact]
    public async Task Dev_routes_are_absent_unless_switched_on()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync("/dev/calls", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/inbox/AB1234")).StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/demo")]
    [InlineData("/demo/console.js")]
    [InlineData("/dev/tools")]
    [InlineData("/dev/accounts")]
    public async Task The_demo_console_is_absent_wherever_the_dev_routes_are(string path)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(path)).StatusCode);
    }

    private Task<HttpResponseMessage> PostJsonAsync(string path, string json, string? secret = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (secret is not null)
        {
            request.Headers.Add("x-webhook-secret", secret);
        }

        return _client.SendAsync(request);
    }
}
