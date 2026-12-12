using System.Net;
using System.Text;
using Plaza.Gateway.Clients;
using Xunit;

namespace Plaza.EndToEnd.Tests;

/// <summary>How the gateway talks to the assistant, against a stand-in that answers as told.</summary>
public sealed class AssistantClientTests
{
    [Fact]
    public async Task The_customer_is_sent_with_every_message()
    {
        var customer = Guid.NewGuid();
        var assistant = new StubAssistant(HttpStatusCode.OK, """{"reply":"Hello","cart":null,"blocked":null}""");

        var (turn, error) = await Client(assistant).SendAsync(customer, Guid.NewGuid(), "Hello", TestContext.Current.CancellationToken);

        Assert.Equal("Hello", turn!.Reply);
        Assert.Null(error);
        Assert.Equal([customer.ToString("D")], assistant.Request!.Headers.GetValues(AssistantClient.CustomerHeader));
    }

    [Theory]
    [InlineData("""{"title":"Conversation limit reached","status":429,"reason":"conversation_budget_exhausted"}""", AssistantClient.ConversationExhausted)]
    [InlineData("""{"title":"Too many messages","status":429,"reason":"rate_limited"}""", AssistantClient.TooManyMessages)]
    // Without a reason, a new conversation is not suggested: it would not help a customer sending too fast.
    [InlineData("", AssistantClient.TooManyMessages)]
    public async Task A_used_up_conversation_and_a_customer_sending_too_fast_get_different_answers(string body, string expected)
    {
        var (turn, error) = await Client(new StubAssistant(HttpStatusCode.TooManyRequests, body))
            .SendAsync(Guid.NewGuid(), Guid.NewGuid(), "Hello", TestContext.Current.CancellationToken);

        Assert.Null(turn);
        Assert.Equal(expected, error);
    }

    private static AssistantClient Client(StubAssistant assistant) =>
        new(new HttpClient(assistant) { BaseAddress = new Uri("http://assistant") });

    private sealed class StubAssistant(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
            });
        }
    }
}
