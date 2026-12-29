// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class OpenAIChatClientTests
	{
		sealed class Server : HttpMessageHandler
		{
			internal string? Request;
			internal string? Body;
			internal string Response = "";
			internal string MediaType = "application/json";

			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Request = $"{request.Method} {request.RequestUri}";
				Assert.That (request.Headers.Authorization, Is.Null);
				Body = request.Content == null ? null : await request.Content.ReadAsStringAsync (cancellationToken);

				return new HttpResponseMessage (HttpStatusCode.OK) { Content = new StringContent (Response, Encoding.UTF8, MediaType) };
			}
		}

		/// <summary>
		/// Rejects remote addresses, embedded credentials and URLs that could change the API route.
		/// </summary>
		[TestCase ("https://example.org/v1")]
		[TestCase ("http://localhost.example.org/v1")]
		[TestCase ("http://192.168.1.2:8080/v1")]
		[TestCase ("http://user:password@localhost/v1")]
		[TestCase ("http://localhost/v1?key=value")]
		[TestCase ("http://localhost/v1#other")]
		[TestCase ("file:///v1")]
		[TestCase ("localhost:1234")]
		public void RequiresLocalBaseUrl (string endpoint)
		{
			Assert.Throws<ArgumentException> (() => new OpenAIChatClient (endpoint));
		}

		/// <summary>
		/// Both operations preserve the configured API prefix and use the exact selected model.
		/// </summary>
		[Test]
		public async Task ListsModelsAndRequestsOneCompletion ()
		{
			var server = new Server { Response = """{"data":[{"id":"tiny:1"},{"id":"other"},{"id":"tiny:1"}]}""" };
			using var http = new HttpClient (server);
			var client = new OpenAIChatClient ("http://[::1]:8080/custom/v1", http);

			Assert.That (await client.ListModelsAsync (default), Is.EqualTo (new[] { "other", "tiny:1" }));
			Assert.That (server.Request, Is.EqualTo ("GET http://[::1]:8080/custom/v1/models"));
			Assert.That (server.Body, Is.Null);

			server.Response = """{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""";
			Assert.That (await client.CompleteAsync ("tiny:1", "Say \"OK\".", default), Is.EqualTo ("OK"));
			Assert.That (server.Request, Is.EqualTo ("POST http://[::1]:8080/custom/v1/chat/completions"));

			using var body = JsonDocument.Parse (server.Body!);
			var root = body.RootElement;
			var message = root.GetProperty ("messages").EnumerateArray ().Single ();

			Assert.That (root.GetProperty ("model").GetString (), Is.EqualTo ("tiny:1"));
			Assert.That (root.GetProperty ("stream").GetBoolean (), Is.False);
			Assert.That (message.GetProperty ("role").GetString (), Is.EqualTo ("user"));
			Assert.That (message.GetProperty ("content").GetString (), Is.EqualTo ("Say \"OK\"."));
		}

		/// <summary>
		/// Only assistant content is previewed. Neither a truncated stream nor a token limit completes a summary.
		/// </summary>
		[AvaloniaTest]
		public async Task SummaryStreamsOnlyAssistantTextAndRequiresCompletion ()
		{
			const string chunks = """
				data: {"choices":[{"delta":{"role":"assistant","reasoning_content":"private"}}]}

				data: {"choices":[{"delta":{"content":"Gate "},"finish_reason":null}]}

				data: {"choices":[{"delta":{"content":"3"}}]}
				""" + "\n\n";
			const string end = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
			var server = new Server { Response = chunks + end, MediaType = "text/event-stream" };
			using var http = new HttpClient (server);
			var client = new OpenAIChatClient ("http://localhost:1234/v1", http);
			var mail = new ScoutMail (["Board at gate 3"], false, false);
			using var timing = ActionTiming.Start ("Scout.Test");
			string? preview = null;
			var progress = new ScoutSummaryProgress (timing, false, text => preview = text);

			var answer = await client.CompleteAsync ("tiny", [], "Summarize", mail, default, progress);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (JsonElement.Parse (server.Body!).GetProperty ("stream").GetBoolean (), Is.True);
			Assert.That (preview, Is.EqualTo ("Gate 3"));
			Assert.That (answer, Is.EqualTo (preview));

			server.Response = chunks;
			Assert.ThrowsAsync<JsonException> (() => client.CompleteAsync ("tiny", [], "Summarize", mail, default, progress));
			server.Response = chunks + end.Replace ("stop", "length");
			Assert.ThrowsAsync<JsonException> (() => client.CompleteAsync ("tiny", [], "Summarize", mail, default, progress));
		}

		/// <summary>
		/// A loopback service cannot redirect a request to another endpoint.
		/// </summary>
		[Test]
		public async Task RedirectIsReturnedAsAnError ()
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (5));

			listener.Start ();
			var client = new OpenAIChatClient ($"http://{listener.LocalEndpoint}/v1");
			var request = client.ListModelsAsync (stop.Token);
			using var peer = await listener.AcceptTcpClientAsync (stop.Token);
			using var stream = peer.GetStream ();
			using var reader = new StreamReader (stream);

			while (!string.IsNullOrEmpty (await reader.ReadLineAsync (stop.Token))) {
			}

			await stream.WriteAsync ("HTTP/1.1 307 Temporary Redirect\r\nLocation: /another-server\r\nContent-Length: 0\r\n\r\n"u8.ToArray (), stop.Token);
			var error = Assert.ThrowsAsync<HttpRequestException> (() => request);

			Assert.That (error!.StatusCode, Is.EqualTo (HttpStatusCode.TemporaryRedirect));
		}

		/// <summary>
		/// A successful HTTP status alone does not establish that the selected model can chat.
		/// </summary>
		[TestCase ("""{"error":"not a chat model"}""")]
		[TestCase ("""{"choices":[]}""")]
		[TestCase ("""{"choices":[{"message":{"content":null}}]}""")]
		public void RequiresChatReply (string response)
		{
			using var http = new HttpClient (new Server { Response = response });
			var client = new OpenAIChatClient ("http://127.0.0.1:11434/v1/", http);

			Assert.ThrowsAsync<JsonException> (() => client.CompleteAsync ("tiny", "Hello", default));
		}
	}
}
