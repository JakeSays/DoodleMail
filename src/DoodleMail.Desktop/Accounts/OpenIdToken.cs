// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Verifies the signed part of an OpenID Connect token using a provider's fixed key endpoint.
	/// </summary>
	internal static class OpenIdToken
	{
		static string? Text (JsonElement element, string name)
		{
			return element.ValueKind == JsonValueKind.Object && element.TryGetProperty (name, out var field) &&
				field.ValueKind == JsonValueKind.String ? field.GetString () : null;
		}

		/// <summary>
		/// Returns the signed claims after verifying RS256 with the provider's published key.
		/// </summary>
		/// <remarks>
		/// The caller supplies a nonredirecting client and a trusted JWKS URL, never a token-supplied URL.
		/// Each provider must still check issuer, audience, lifetime and any request-specific claims.
		/// </remarks>
		internal static async Task<JsonElement> VerifySignatureAsync (HttpClient http, string endpoint, string provider, string idToken,
			CancellationToken cancellationToken)
		{
			var parts = idToken.Split ('.');
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			timeout.CancelAfter (http.Timeout);

			try {
				if (parts.Length != 3)
					throw new FormatException ();

				var header = JsonElement.Parse (Base64Url.DecodeFromChars (parts[0]));
				var payload = JsonElement.Parse (Base64Url.DecodeFromChars (parts[1]));
				var signature = Base64Url.DecodeFromChars (parts[2]);

				if (payload.ValueKind != JsonValueKind.Object || Text (header, "alg") != "RS256" || Text (header, "kid") is not { Length: > 0 } kid)
					throw new FormatException ();

				using var response = await http.GetAsync (endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

				response.EnsureSuccessStatusCode ();

				await response.Content.LoadIntoBufferAsync (256 * 1024, timeout.Token).ConfigureAwait (false);
				using var data = JsonDocument.Parse (await response.Content.ReadAsByteArrayAsync (timeout.Token).ConfigureAwait (false));

				if (data.RootElement.ValueKind != JsonValueKind.Object || !data.RootElement.TryGetProperty ("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
					throw new FormatException ();

				foreach (var jwk in keys.EnumerateArray ()) {
					if (Text (jwk, "kid") != kid || Text (jwk, "kty") != "RSA" || Text (jwk, "use") is not (null or "sig") ||
						Text (jwk, "alg") is not (null or "RS256") || Text (jwk, "n") is not { } modulus || Text (jwk, "e") is not { } exponent)
						continue;

					using var key = RSA.Create ();

					key.ImportParameters (new RSAParameters { Modulus = Base64Url.DecodeFromChars (modulus), Exponent = Base64Url.DecodeFromChars (exponent) });

					if (key.VerifyData (Encoding.ASCII.GetBytes (parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
						return payload;
				}
			} catch (Exception ex) when (ex is FormatException or JsonException or CryptographicException) {
				throw new InvalidOperationException ($"The {provider} ID token or signing key is malformed.", ex);
			}

			throw new InvalidOperationException ($"The {provider} ID token signature could not be verified.");
		}
	}
}
