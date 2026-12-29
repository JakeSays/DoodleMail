// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DoodleMail.Desktop {
	internal sealed partial class ChatGPTAccounts
	{
		const string Issuer = "https://auth.openai.com";
		const string DynamicClient = "dynamic_agent_client";

		/// <summary>
		/// Identifies both the resource requested during OAuth and the only origin for API requests.
		/// </summary>
		internal const string Resource = "https://api.openai.com/v1";

		static string RandomValue () => Base64Url.EncodeToString (RandomNumberGenerator.GetBytes (32));

		static HttpListener StartCallback (out string redirect)
		{
			int port;

			using (var probe = new TcpListener (IPAddress.Loopback, 0)) {
				probe.Start ();
				port = ((IPEndPoint) probe.LocalEndpoint).Port;
			}

			var listener = new HttpListener ();

			redirect = $"http://127.0.0.1:{port}/auth/callback";
			listener.Prefixes.Add ($"http://127.0.0.1:{port}/auth/");
			listener.Start ();

			return listener;
		}

		static async Task<(string Client, string Code)> ReceiveAsync (HttpListener listener, string state, string? client, CancellationToken cancellationToken)
		{
			while (true) {
				var context = await listener.GetContextAsync ().WaitAsync (cancellationToken);
				var query = context.Request.QueryString;
				using var response = context.Response;

				if (context.Request.HttpMethod != "GET" || context.Request.Url?.AbsolutePath != "/auth/callback" || query["state"] != state) {
					response.StatusCode = 404;
					continue;
				}

				var issued = query["client_id"] ?? client;
				var code = query["code"];
				var body = Encoding.UTF8.GetBytes (Localization.Settings.ScoutChatGPTReturn);

				response.Headers["Cache-Control"] = "no-store";
				response.ContentType = "text/plain; charset=utf-8";
				response.ContentLength64 = body.Length;

				await response.OutputStream.WriteAsync (body, cancellationToken);

				if (query["error"] != null)
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTDenied);

				if (string.IsNullOrWhiteSpace (issued) || issued == DynamicClient || issued.Contains (',') ||
					(client != null && client != issued) || string.IsNullOrWhiteSpace (code) || code.Contains (',') ||
					(query["iss"] is { } issuer && issuer != Issuer))
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTMismatch);

				return (issued, code);
			}
		}

		async Task<ChatGPTRegistration> AuthorizeAsync (string host, ChatGPTRegistration? previous, CancellationToken cancellationToken)
		{
			var client = previous?.ClientId;

			for (int attempt = 0; ; attempt++) {
				var state = RandomValue ();
				var nonce = RandomValue ();
				var verifier = RandomValue ();
				using var listener = StartCallback (out var redirect);
				var parameters = new Dictionary<string, string> {
					["response_type"] = "code", ["client_id"] = client ?? DynamicClient, ["ext_agent_host_id"] = host,
					["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
					["redirect_uri"] = redirect, ["resource"] = Resource, ["state"] = state, ["nonce"] = nonce,
					["code_challenge_method"] = "S256",
					["code_challenge"] = Base64Url.EncodeToString (SHA256.HashData (Encoding.ASCII.GetBytes (verifier)))
				};

				if (client == null)
					parameters["agent_name_hint"] = "Doodle Mail";

				if (previous?.Tokens is { } saved) {
					parameters["id_token_hint"] = saved.Identity;

					if (!saved.CanUsePlan)
						parameters["prompt"] = "consent";
				}

				using var query = new FormUrlEncodedContent (parameters);
				var url = Issuer + "/api/accounts/authorize?" + await query.ReadAsStringAsync (cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (!openBrowser (url))
					throw new ChatGPTException (Localization.Settings.CannotOpenLinkInBrowser);

				var callback = await ReceiveAsync (listener, state, client, cancellationToken);

				listener.Stop ();
				client = callback.Client;
				JsonElement result;

				try {
					result = await RequestTokensAsync (client, new Dictionary<string, string> {
						["grant_type"] = "authorization_code", ["code"] = callback.Code,
						["code_verifier"] = verifier, ["redirect_uri"] = redirect
					}, cancellationToken);
				} catch (ChatGPTException ex) when (ex.Code == "invalid_grant" && attempt == 0) {
					continue;
				}

				var identity = Required (result, "id_token");
				var claims = await OpenIdToken.VerifySignatureAsync (Http, Issuer + "/.well-known/jwks.json", "OpenAI", identity, cancellationToken);
				var subject = Required (claims, "sub");
				var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds ();

				if (Text (claims, "iss") != Issuer || Text (claims, "nonce") != nonce || !MatchesAudience (claims, client) ||
					!claims.TryGetProperty ("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64 (out long expires) || expires <= now ||
					(claims.TryGetProperty ("iat", out var iat) && (iat.ValueKind != JsonValueKind.Number || !iat.TryGetInt64 (out long issued) || issued > now + 300)) ||
					(previous != null && previous.Subject != subject))
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTMismatch);

				return new ChatGPTRegistration (previous?.Id ?? Guid.NewGuid (), client, subject, Text (claims, "email") ?? "ChatGPT",
					ReadTokens (result, identity, null));
			}
		}

		static bool MatchesAudience (JsonElement claims, string client)
		{
			if (!claims.TryGetProperty ("aud", out var audience) || (Text (claims, "azp") is { } party && party != client))
				return false;

			return audience.ValueKind == JsonValueKind.String ? audience.GetString () == client :
				audience.ValueKind == JsonValueKind.Array && (audience.GetArrayLength () == 1 || Text (claims, "azp") == client) &&
				audience.EnumerateArray ().Any (item => item.ValueKind == JsonValueKind.String && item.GetString () == client);
		}

		async Task<JsonElement> RequestTokensAsync (string client, Dictionary<string, string> form, CancellationToken cancellationToken)
		{
			form["client_id"] = client;
			form["resource"] = Resource;

			using var content = new FormUrlEncodedContent (form);
			using var response = await Http.PostAsync (Issuer + "/api/accounts/oauth/token", content, cancellationToken);
			var result = JsonElement.Parse (await response.Content.ReadAsByteArrayAsync (cancellationToken));

			if (!response.IsSuccessStatusCode || Text (result, "error") != null)
				throw ChatGPTException.FromResponse (response, result);

			return result;
		}

		static ChatGPTTokens ReadTokens (JsonElement result, string identity, ChatGPTTokens? previous)
		{
			var scope = Text (result, "scope") ?? previous?.Scope ?? string.Empty;
			var refresh = Text (result, "refresh_token") ?? previous?.Refresh;

			if (!scope.Split (' ').Contains ("chatgpt.tokens.use.direct"))
				return new ChatGPTTokens (identity, string.Empty, refresh, scope, 0);

			if (!string.Equals (Text (result, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
				!result.TryGetProperty ("expires_in", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
				!expiry.TryGetInt32 (out int seconds) || seconds <= 0)
				throw new JsonException ();

			return new ChatGPTTokens (identity, Required (result, "access_token"), refresh, scope, DateTimeOffset.UtcNow.ToUnixTimeSeconds () + seconds);
		}

		/// <summary>
		/// Reads an optional string from a provider object without converting other JSON values.
		/// </summary>
		internal static string? Text (JsonElement item, string name)
		{
			return item.ValueKind == JsonValueKind.Object && item.TryGetProperty (name, out var value) &&
				value.ValueKind == JsonValueKind.String ? value.GetString () : null;
		}

		/// <summary>
		/// Requires a nonblank provider field without including response data in diagnostics.
		/// </summary>
		internal static string Required (JsonElement item, string name)
		{
			var value = Text (item, name);

			return !string.IsNullOrWhiteSpace (value) ? value : throw new JsonException ();
		}
	}
}
