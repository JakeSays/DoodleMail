// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class ScoutTokenMeterTests
	{
		sealed class Server : HttpMessageHandler
		{
			internal string Usage = "null";

			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var body = """{"choices":[{"message":{"content":"OK"}}],"usage":""" + Usage + "}";

				return Task.FromResult (new HttpResponseMessage (HttpStatusCode.OK) { Content = new StringContent (body) });
			}
		}

		/// <summary>
		/// Counts every completion after warm-up, prices cached tokens only once and resets for a local miss.
		/// </summary>
		[Test]
		public async Task SeparatesQuestionsAndPricesRepeatedPrompts ()
		{
			var server = new Server ();
			var meter = new ScoutTokenMeter (server);
			using var http = new HttpClient (meter);
			var client = new OpenAIChatClient ("http://127.0.0.1:11434/v1", http);
			var rates = new ScoutTokenMeter.Rates (2m, 8m, 0.5m);

			await client.CompleteAsync ("test", "Warm up", default);
			meter.Take ();
			server.Usage = """{"prompt_tokens":100,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens":10}""";
			await client.CompleteAsync ("test", "Search", default);
			server.Usage = """{"prompt_tokens":150,"prompt_tokens_details":{"cached_tokens":80},"completion_tokens":20}""";
			Assert.That (await client.CompleteAsync ("test", "Answer", default), Is.EqualTo ("OK"));

			var usage = meter.Take ();

			Assert.That (usage, Is.EqualTo (new ScoutTokenMeter.Usage (2, 250, 80, 30)));
			Assert.That (rates.Estimate (usage), Is.EqualTo (0.000620m));
			Assert.That (rates.Estimate (meter.Take ()), Is.Zero);
		}

		/// <summary>
		/// Missing cache details allow flat input pricing, but an unmetered turn invalidates the total.
		/// </summary>
		[Test]
		public async Task DoesNotUnderpriceMissingUsage ()
		{
			var server = new Server { Usage = """{"prompt_tokens":100,"completion_tokens":10}""" };
			var meter = new ScoutTokenMeter (server);
			using var http = new HttpClient (meter);
			var client = new OpenAIChatClient ("http://127.0.0.1:11434/v1", http);
			var flat = new ScoutTokenMeter.Rates (2m, 8m);

			await client.CompleteAsync ("test", "First", default);
			var first = meter.Take ();

			Assert.That (flat.Estimate (first), Is.EqualTo (0.000280m));
			Assert.That (new ScoutTokenMeter.Rates (2m, 8m, 0.5m).Estimate (first), Is.Null);

			server.Usage = "null";
			await client.CompleteAsync ("test", "Second", default);
			Assert.That (flat.Estimate (first.Add (meter.Take ())), Is.Null);
		}
	}
}
