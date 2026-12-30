// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Collections.Specialized;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class ChatGPTTests
	{
		sealed class OpenAI : HttpMessageHandler
		{
			readonly RSA key = RSA.Create (2048);
			readonly HttpClient browser = new HttpClient (new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
			internal readonly List<NameValueCollection> Attempts = [];
			internal readonly List<JsonElement> Requests = [];
			internal readonly Queue<string> Events = [];
			internal string Client = "workspace-one";
			internal string Subject = "source";
			internal string? Fault;
			internal int Refreshes;
			internal Task Callback = Task.CompletedTask;

			/// <summary>
			/// Sends a synthetic redirect to the real loopback listener, never to an external browser.
			/// </summary>
			internal bool Open (string url)
			{
				var uri = new Uri (url);
				var query = HttpUtility.ParseQueryString (uri.Query);
				var redirect = new Uri (query["redirect_uri"]!);

				Assert.That (uri.GetLeftPart (UriPartial.Path), Is.EqualTo ("https://auth.openai.com/api/accounts/authorize"));
				Assert.That (redirect.Scheme, Is.EqualTo ("http"));
				Assert.That (redirect.Host, Is.EqualTo ("127.0.0.1"));
				Assert.That (redirect.AbsolutePath, Is.EqualTo ("/auth/callback"));
				Assert.That (query["resource"], Is.EqualTo ("https://api.openai.com/v1"));
				Assert.That (query["scope"]!.Split (' '), Does.Contain ("chatgpt.tokens.use.direct"));
				Assert.That (query["code_challenge_method"], Is.EqualTo ("S256"));
				Assert.That (query["state"], Is.Not.Empty);
				Assert.That (query["nonce"], Is.Not.Empty);
				Attempts.Add (query);
				Callback = RedirectAsync (redirect, query);
				return true;
			}

			async Task RedirectAsync (Uri redirect, NameValueCollection query)
			{
				using var wrong = await browser.GetAsync (redirect + "?state=foreign&code=bad&client_id=foreign");
				var result = Fault == "denied" ? "&error=access_denied" : "&code=one-time";

				if (query["client_id"] == "dynamic_agent_client" && Fault != "missing-client")
					result += "&client_id=" + Client;
				if (Fault == "wrong-client")
					result += "&client_id=another";

				using var correct = await browser.GetAsync (redirect + "?state=" + query["state"] + result);

				Assert.That (wrong.StatusCode, Is.EqualTo (HttpStatusCode.NotFound));
				Assert.That (correct.StatusCode, Is.EqualTo (HttpStatusCode.OK));
			}

			static HttpResponseMessage Json (string body, HttpStatusCode status = HttpStatusCode.OK)
			{
				return new HttpResponseMessage (status) { Content = new StringContent (body, Encoding.UTF8, "application/json") };
			}

			string Identity (NameValueCollection query)
			{
				var claims = new JsonObject {
					["iss"] = Fault == "issuer" ? "other" : "https://auth.openai.com",
					["aud"] = Fault == "audience" ? "other" : Client,
					["nonce"] = Fault == "nonce" ? "other" : query["nonce"],
					["exp"] = DateTimeOffset.UtcNow.AddMinutes (Fault == "expired" ? -1 : 5).ToUnixTimeSeconds (),
					["sub"] = Subject, ["email"] = "test@example.org"
				};
				var signed = Base64Url.EncodeToString ("""{"alg":"RS256","kid":"test"}"""u8) + "." +
					Base64Url.EncodeToString (Encoding.UTF8.GetBytes (claims.ToJsonString ()));
				var signature = key.SignData (Encoding.ASCII.GetBytes (signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

				if (Fault == "signature")
					signature[0] ^= 1;

				return signed + "." + Base64Url.EncodeToString (signature);
			}

			HttpResponseMessage Tokens (NameValueCollection form)
			{
				var query = Attempts.Last ();
				bool refresh = form["grant_type"] == "refresh_token";

				Assert.That (form["client_id"], Is.EqualTo (Client));
				Assert.That (form["client_secret"], Is.Null);
				Assert.That (form["resource"], Is.EqualTo (query["resource"]));
				if (refresh) {
					Assert.That (form["refresh_token"], Is.EqualTo ("renew-0"));
					Assert.That (form["scope"], Is.Null);
					Refreshes++;
					if (Fault == "revoked")
						return Json ("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
				} else {
					Assert.That (form["grant_type"], Is.EqualTo ("authorization_code"));
					Assert.That (form["code"], Is.EqualTo ("one-time"));
					Assert.That (form["redirect_uri"], Is.EqualTo (query["redirect_uri"]));
					Assert.That (Base64Url.EncodeToString (SHA256.HashData (Encoding.ASCII.GetBytes (form["code_verifier"]!))),
						Is.EqualTo (query["code_challenge"]));
				}

				return Json (new JsonObject {
					["id_token"] = refresh ? null : Identity (query), ["access_token"] = "access-" + Client,
					["refresh_token"] = "renew-" + Refreshes, ["token_type"] = "Bearer",
					["scope"] = Fault == "consent" ? "openid email chatgpt.tokens.use.direct.other" : "openid chatgpt.tokens.use.direct",
					["expires_in"] = Fault == "renew" && !refresh ? 10 : 3600
				}.ToJsonString ());
			}

			/// <summary>
			/// Only accepts the documented OAuth, catalog and streaming requests.
			/// </summary>
			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync (cancellationToken);

				switch (request.RequestUri!.AbsoluteUri) {
				case "https://auth.openai.com/api/accounts/oauth/token":
					return Tokens (HttpUtility.ParseQueryString (body));
				case "https://auth.openai.com/.well-known/jwks.json":
					var rsa = key.ExportParameters (false);

					return Json ($$"""
						{"keys":[{"kid":"test","kty":"RSA","n":"{{Base64Url.EncodeToString (rsa.Modulus)}}","e":"{{Base64Url.EncodeToString (rsa.Exponent)}}"}]}
						""");
				case "https://auth.openai.com/api/accounts/oauth/revoke":
					var form = HttpUtility.ParseQueryString (body);

					Assert.That (form["client_id"], Is.EqualTo (Client));
					Assert.That (form["token"], Is.EqualTo ("renew-" + Refreshes));
					Assert.That (form["token_type_hint"], Is.EqualTo ("refresh_token"));
					return new HttpResponseMessage (Fault == "offline" ? HttpStatusCode.BadGateway : HttpStatusCode.OK);
				case "https://api.openai.com/v1/models":
					Assert.That (request.Headers.Authorization!.ToString (), Is.EqualTo ("Bearer access-" + Client));
					return Json ("""
						{"models":[{"visibility":"hide"},
							{"visibility":"list","slug":"z","display_name":"First","supported_reasoning_levels":[{"effort":"low"}]},
							{"visibility":"list","slug":"a","display_name":"Second"}]}
						""");
				case "https://api.openai.com/v1/responses":
					Assert.That (request.Method, Is.EqualTo (HttpMethod.Post));
					Assert.That (request.Headers.Authorization!.ToString (), Is.EqualTo ("Bearer access-" + Client));
					Requests.Add (JsonElement.Parse (body));
					if (Fault == "policy")
						return Json ("""{"detail":"private diagnostic"}""", HttpStatusCode.Forbidden);

					return new HttpResponseMessage (HttpStatusCode.OK) {
						Content = new StringContent (Events.Dequeue (), Encoding.UTF8, "text/event-stream")
					};
				default:
					throw new AssertionException ("Unexpected endpoint");
				}
			}

			/// <summary>
			/// Releases the test signing key and loopback client.
			/// </summary>
			protected override void Dispose (bool disposing)
			{
				if (disposing) {
					key.Dispose ();
					browser.Dispose ();
				}
				base.Dispose (disposing);
			}
		}

		DirectoryInfo root = null!;
		OpenAI server = null!;
		HttpClient http = null!;
		ChatGPTAccounts accounts = null!;
		CancellationTokenSource stop = null!;

		[SetUp]
		public void SetUp ()
		{
			root = Directory.CreateTempSubdirectory ("doodlemail-chatgpt-");
			server = new OpenAI ();
			http = new HttpClient (server);
			accounts = new ChatGPTAccounts (root.FullName, http, server.Open);
			stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
		}

		[TearDown]
		public async Task TearDown ()
		{
			try {
				await server.Callback.WaitAsync (stop.Token);
			} finally {
				stop.Dispose ();
				http.Dispose ();
				root.Delete (true);
			}
		}

		[TestCase ("denied")]
		[TestCase ("missing-client")]
		[TestCase ("nonce")]
		[TestCase ("issuer")]
		[TestCase ("audience")]
		[TestCase ("expired")]
		[TestCase ("signature")]
		public void UnverifiedRegistrationNeverEnablesInference (string fault)
		{
			server.Fault = fault;
			Assert.That (async () => await accounts.SignInAsync (Guid.Empty, stop.Token),
				Throws.InstanceOf<ChatGPTException> ().Or.InstanceOf<InvalidOperationException> ());
			Assert.That (accounts.List (), Is.Empty);
			Assert.That (server.Requests, Is.Empty);
		}

		[Test]
		public async Task IdentityOnlyGrantRequiresExplicitConsentAndMatchingRegistration ()
		{
			server.Fault = "consent";
			var id = await accounts.SignInAsync (Guid.Empty, stop.Token);
			var first = server.Attempts.Single ();

			Assert.That (first["client_id"], Is.EqualTo ("dynamic_agent_client"));
			Assert.That (first["agent_name_hint"], Is.EqualTo ("Doodle Mail"));
			Assert.That (first["ext_agent_host_id"], Does.StartWith ("urn:uuid:"));
			Assert.That (accounts.List ().Single ().CanUsePlan, Is.False);
			Assert.That (await accounts.WelcomeAsync (id, default), Is.False);
			Assert.ThrowsAsync<ChatGPTException> (() => accounts.AccessAsync (id, default));
			server.Fault = "wrong-client";
			Assert.ThrowsAsync<ChatGPTException> (() => accounts.SignInAsync (id, stop.Token));
			server.Fault = null;
			server.Subject = "other";
			Assert.ThrowsAsync<ChatGPTException> (() => accounts.SignInAsync (id, stop.Token));
			Assert.That (accounts.List ().Single ().CanUsePlan, Is.False);
			server.Subject = "source";
			Assert.That (await accounts.SignInAsync (id, stop.Token), Is.EqualTo (id));
			var next = server.Attempts.Last ();

			Assert.That (next["client_id"], Is.EqualTo (server.Client));
			Assert.That (next["ext_agent_host_id"], Is.EqualTo (first["ext_agent_host_id"]));
			Assert.That (next["state"], Is.Not.EqualTo (first["state"]));
			Assert.That (next["nonce"], Is.Not.EqualTo (first["nonce"]));
			Assert.That (next["agent_name_hint"], Is.Null);
			Assert.That (next["id_token_hint"], Is.Not.Empty);
			Assert.That (next["prompt"], Is.EqualTo ("consent"));
			Assert.That (await accounts.WelcomeAsync (id, default), Is.True);
			Assert.That (await accounts.WelcomeAsync (id, default), Is.False);
		}

		[TestCase (true)]
		[TestCase (false)]
		public async Task ProtectedRotatingGrantSurvivesRestartAndSignOutKeepsMapping (bool online)
		{
			server.Fault = "renew";
			var id = await accounts.SignInAsync (Guid.Empty, stop.Token);
			var reopened = new ChatGPTAccounts (root.FullName, http, server.Open);
			var results = await Task.WhenAll (reopened.AccessAsync (id, default), reopened.AccessAsync (id, default));

			Assert.That (results.Distinct ().Single (), Is.EqualTo ("access-workspace-one"));
			Assert.That (server.Refreshes, Is.EqualTo (1));
			Assert.That (File.ReadAllText (Path.Combine (root.FullName, "scout-chatgpt.dat")),
				Does.Not.Contain ("renew-1").And.Not.Contain ("access-workspace-one").And.Not.Contain ("test@example.org"));
			server.Fault = online ? null : "offline";
			Assert.That (await accounts.SignOutAsync (id, stop.Token), Is.EqualTo (online));
			Assert.That (reopened.List ().Single ().SignedIn, Is.False);
			Assert.ThrowsAsync<ChatGPTException> (() => accounts.AccessAsync (id, default));
			await reopened.SignInAsync (id, stop.Token);
			Assert.That (server.Attempts.Last ()["id_token_hint"], Is.Null);
			Assert.That (server.Attempts.Last ()["client_id"], Is.EqualTo (server.Client));
		}

		[Test]
		public async Task TerminalRefreshErrorClearsOnlyTheSelectedSession ()
		{
			var first = await accounts.SignInAsync (Guid.Empty, stop.Token);

			server.Client = "workspace-two";
			server.Fault = "renew";
			var second = await accounts.SignInAsync (Guid.Empty, stop.Token);

			Assert.That (accounts.List ().Select (item => item.Label).Distinct ().Count (), Is.EqualTo (2));
			server.Fault = "revoked";
			Assert.ThrowsAsync<ChatGPTException> (() => accounts.AccessAsync (second, default));
			Assert.That (accounts.List ().Single (item => item.Id == second).SignedIn, Is.False);
			Assert.That (await accounts.AccessAsync (first, default), Is.EqualTo ("access-workspace-one"));
		}

		const string Answer = "data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Gate 3 [1]\"}]}]}}\n\n";

		static string Call (string name, string args)
		{
			var item = new JsonObject { ["type"] = "function_call", ["namespace"] = "mail", ["name"] = name, ["call_id"] = name, ["arguments"] = args };

			return "event: response.completed\r\ndata: {\"type\":\"response.completed\",\"response\":{\"output\":[" + item.ToJsonString () + "]}}\r\n\r\n";
		}

		/// <summary>
		/// The completed response replaces provisional text, and ordinary chat keeps the model's default effort.
		/// </summary>
		[AvaloniaTest]
		public async Task SummaryUsesCatalogEffortAndOnlyReturnsCompletedText ()
		{
			var id = await accounts.SignInAsync (Guid.Empty, stop.Token);
			var client = new ChatGPTClient (accounts);
			var models = await client.ListModelsAsync (id, stop.Token);
			var selection = new ScoutConnection ("", models[0].Slug) { ChatGPTAccount = id, SupportsLowEffort = models[0].SupportsLowEffort };
			var mail = new ScoutMail (["Gate 3"], false, false);
			using var timing = ActionTiming.Start ("Scout.Test");
			string? preview = null;
			var progress = new ScoutSummaryProgress (timing, selection.SupportsLowEffort, text => preview = text);

			server.Events.Enqueue ("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Gate\"}\n\n" + Answer);
			var answer = await client.CompleteAsync (selection, [], "Summarize", mail, null, stop.Token, progress);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (preview, Is.EqualTo ("Gate"));
			Assert.That (answer, Is.EqualTo ("Gate 3 [1]"));
			Assert.That (server.Requests.Single ().GetProperty ("reasoning").GetProperty ("effort").GetString (), Is.EqualTo ("low"));
			Assert.That (models[1].SupportsLowEffort, Is.False);

			server.Events.Enqueue (Answer);
			await client.CompleteAsync (selection, [], "Hello", null, null, stop.Token);
			Assert.That (server.Requests.Last ().TryGetProperty ("reasoning", out _), Is.False);
		}

		[Test]
		public async Task CatalogAndStatelessToolTurnsUseOnlyVerifiedMail ()
		{
			var id = await accounts.SignInAsync (Guid.Empty, stop.Token);
			var client = new ChatGPTClient (accounts);
			var models = await client.ListModelsAsync (id, stop.Token);
			var selection = new ScoutConnection ("", models[0].Slug) { ChatGPTAccount = id };
			var row = new ArchiveRow (1, Guid.CreateVersion7 (), "Flight", "Private sender");
			var hit = new SearchHit (new Location (Destination.Inbox), "Private folder", row, null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			var source = new ScoutSource (hit, "Boston gate 3.", query);
			int reads = 0;
			var tools = new ScoutMailTools ((text, mode, sort, previous, _) => {
				if (previous.Length > 0)
					reads++;
				else
					Assert.That ((text, mode, sort), Is.EqualTo (("Boston", ScoutSearchMode.Exact, ScoutSearchSort.Newest)));
				return Task.FromResult (new[] { source });
			});

			Assert.That (models.Select (item => item.Name), Is.EqualTo (new[] { "First", "Second" }));
			server.Events.Enqueue (Call ("search_mail", """{"query":"Boston","mode":"exact","sort":"newest"}"""));
			server.Events.Enqueue (Call ("read_mail", """{"id":1}"""));
			server.Events.Enqueue (Answer);
			var answer = await client.CompleteAsync (selection, [], "Which gate?", null, tools, stop.Token);

			Assert.That (reads, Is.EqualTo (1));
			Assert.That (tools.Sources (answer).Single ().Hit, Is.EqualTo (hit));
			Assert.That (tools.Sources ("Gate 3 [2]"), Is.Empty);
			Assert.That (server.Requests[0].GetProperty ("tools")[0].GetProperty ("type").GetString (), Is.EqualTo ("namespace"));
			Assert.That (server.Requests[1].GetRawText (), Does.Contain ("Flight").And.Not.Contain ("Boston gate"));
			Assert.That (server.Requests[2].GetProperty ("input").GetArrayLength (), Is.EqualTo (5));
			Assert.That (server.Requests[2].GetRawText (), Does.Contain ("Boston gate 3").And.Not.Contain ("Private"));
			server.Events.Enqueue (Answer);
			await client.CompleteAsync (selection, [("Which gate?", answer)], "Confirm", ScoutMail.FromSources (tools.Sources (answer)), null, stop.Token);
			Assert.That (server.Requests.Last ().TryGetProperty ("tools", out _), Is.False);
			Assert.That (server.Requests.Last ().GetProperty ("input").GetArrayLength (), Is.EqualTo (3));
			foreach (var request in server.Requests) {
				Assert.That (request.GetProperty ("model").GetString (), Is.EqualTo ("z"));
				Assert.That (request.GetProperty ("store").GetBoolean (), Is.False);
				Assert.That (request.GetProperty ("stream").GetBoolean (), Is.True);
				Assert.That (request.GetRawText (), Does.Not.Contain ("previous_response_id").And.Not.Contain ("\"system\""));
			}
		}

		[TestCase ("policy")]
		[TestCase ("limit")]
		[TestCase ("truncated")]
		public async Task PartialOrRefusedResponsesNeverBecomeAnswers (string reason)
		{
			var id = await accounts.SignInAsync (Guid.Empty, stop.Token);
			var selection = new ScoutConnection ("", "z") { ChatGPTAccount = id };
			var client = new ChatGPTClient (accounts);
			var stream = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n";

			server.Fault = reason;
			if (reason == "limit")
				stream += "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\"}}}\n\n";
			server.Events.Enqueue (stream);
			var error = Assert.ThrowsAsync<ChatGPTException> (() => client.CompleteAsync (selection, [], "Hello", null, null, stop.Token));

			Assert.That (error!.Message, Is.EqualTo (reason switch {
				"policy" => Localization.Settings.ScoutChatGPTPolicy,
				"limit" => Localization.Settings.ScoutChatGPTLimit,
				_ => Localization.Settings.ScoutChatGPTIncomplete
			}));
			Assert.That (server.Requests, Has.Count.EqualTo (1));
		}
	}
}
