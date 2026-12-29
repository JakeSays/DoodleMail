// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Identifies one workspace registration in the picker, without exposing its credentials.
	/// </summary>
	internal sealed record ChatGPTAccount (Guid Id, string Label, bool SignedIn, bool CanUsePlan)
	{
		/// <summary>
		/// Returns the stable account label, including its registration number.
		/// </summary>
		public override string ToString () => Label;
	}

	/// <summary>
	/// Keeps each client bound to its verified subject, even while signed out.
	/// </summary>
	internal sealed record ChatGPTRegistration (Guid Id, string ClientId, string Subject, string Email, ChatGPTTokens? Tokens)
	{
		/// <summary>
		/// Returns a safe diagnostic identifier rather than formatting the tokens.
		/// </summary>
		public override string ToString () => Id.ToString ();
	}

	/// <summary>
	/// Holds a renewable grant and the last validated identity hint, protected together on disk.
	/// </summary>
	internal sealed record ChatGPTTokens (string Identity, string Access, string? Refresh, string Scope, long Expires)
	{
		/// <summary>
		/// Gets whether the token endpoint granted direct plan usage, not just sign-in.
		/// </summary>
		internal bool CanUsePlan => Scope.Split (' ').Contains ("chatgpt.tokens.use.direct") && Access.Length > 0;

		/// <summary>
		/// Redacts credentials from diagnostics.
		/// </summary>
		public override string ToString () => nameof (ChatGPTTokens);
	}

	/// <summary>
	/// Persists the installation identifier and registrations in stable picker order.
	/// </summary>
	internal sealed record ChatGPTStore (string Host, List<ChatGPTRegistration> Accounts, bool Welcomed);

	/// <summary>
	/// Serializes the protected store without reflection in native builds.
	/// </summary>
	[JsonSerializable (typeof (ChatGPTStore))]
	[JsonSourceGenerationOptions (RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
	internal partial class ChatGPTJson : JsonSerializerContext
	{
	}

	/// <summary>
	/// Manages ChatGPT sign-in and rotating sessions separately from mail accounts and Scout preferences.
	/// </summary>
	/// <remarks>
	/// The shared instance owns the production transport. Tests supply a caller-owned client and private directory.
	/// Token exchanges hold an exclusive file handle so concurrent processes cannot spend the same refresh token.
	/// </remarks>
	internal sealed partial class ChatGPTAccounts
	{
		static readonly byte[] entropy = "DoodleMail.Scout.ChatGPT"u8.ToArray ();
		readonly SemaphoreSlim gate = new SemaphoreSlim (1, 1);
		readonly string path;
		readonly Func<string, bool> openBrowser;

		/// <summary>
		/// Gets the desktop session manager. Creating it neither reads credentials nor opens a connection.
		/// </summary>
		internal static ChatGPTAccounts Shared { get; } = new ChatGPTAccounts (
			Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"),
			new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
				Timeout = TimeSpan.FromSeconds (60), MaxResponseContentBufferSize = 1024 * 1024
			}, DesktopLauncher.Open);

		/// <summary>
		/// Gets the nonredirecting client shared with the Responses transport.
		/// </summary>
		internal HttpClient Http { get; }

		/// <summary>
		/// Binds account operations to one installation and its browser launcher.
		/// </summary>
		internal ChatGPTAccounts (string directory, HttpClient http, Func<string, bool> openBrowser)
		{
			path = Path.Combine (directory, "scout-chatgpt.dat");
			Http = http;
			this.openBrowser = openBrowser;
		}

		ChatGPTStore? Load ()
		{
			byte[] data;

			try {
				data = CredentialProtection.Unprotect (File.ReadAllBytes (path), entropy);
			} catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
				return null;
			}

			try {
				return JsonSerializer.Deserialize (data, ChatGPTJson.Default.ChatGPTStore) ?? throw new JsonException ();
			} finally {
				CryptographicOperations.ZeroMemory (data);
			}
		}

		void Save (ChatGPTStore store)
		{
			var temp = path + "." + Guid.NewGuid ().ToString ("N");
			var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
			var data = JsonSerializer.SerializeToUtf8Bytes (store, ChatGPTJson.Default.ChatGPTStore);

			if (!OperatingSystem.IsWindows ())
				options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

			try {
				using (var stream = new FileStream (temp, options)) {
					stream.Write (CredentialProtection.Protect (data, entropy));
					stream.Flush (true);
				}

				File.Move (temp, path, true);
			} finally {
				CryptographicOperations.ZeroMemory (data);
				File.Delete (temp);
			}
		}

		async Task<T> WithStoreAsync<T> (Func<ChatGPTStore, Task<T>> action, CancellationToken cancellationToken)
		{
			await gate.WaitAsync (cancellationToken);

			try {
				Directory.CreateDirectory (Path.GetDirectoryName (path)!);

				using var lease = File.Open (path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
				var store = Load ();

				if (store == null) {
					store = new ChatGPTStore ("urn:uuid:" + Guid.NewGuid (), [], false);
					Save (store);
				}

				return await action (store);
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Lists local registrations without refreshing tokens or creating a store.
		/// </summary>
		internal ChatGPTAccount[] List ()
		{
			return Load ()?.Accounts.Select ((account, index) => new ChatGPTAccount (account.Id,
				$"{account.Email} (#{index + 1})", account.Tokens != null, account.Tokens?.CanUsePlan == true)).ToArray () ?? [];
		}

		static ChatGPTRegistration Find (ChatGPTStore store, Guid id)
		{
			return store.Accounts.Find (account => account.Id == id) ?? throw new ChatGPTException (Localization.Settings.ScoutChatGPTSignIn);
		}

		/// <summary>
		/// Validates a new registration or reauthorizes the selected one without replacing a different subject.
		/// </summary>
		internal async Task<Guid> SignInAsync (Guid id, CancellationToken cancellationToken)
		{
			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			stop.CancelAfter (TimeSpan.FromMinutes (5));

			var snapshot = await WithStoreAsync (store => Task.FromResult (store), stop.Token);
			var previous = id == Guid.Empty ? null : Find (snapshot, id);
			var registration = await AuthorizeAsync (snapshot.Host, previous, stop.Token);

			return await WithStoreAsync (store => {
				var current = store.Accounts.Find (item => item.ClientId == registration.ClientId);

				if (store.Host != snapshot.Host || current != previous)
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTMismatch);

				if (previous == null)
					store.Accounts.Add (registration);
				else
					store.Accounts[store.Accounts.IndexOf (previous)] = registration;

				Save (store);

				return Task.FromResult (registration.Id);
			}, stop.Token);
		}

		/// <summary>
		/// Claims the first plan-use confirmation once per installation, never for identity-only grants.
		/// </summary>
		internal Task<bool> WelcomeAsync (Guid id, CancellationToken cancellationToken)
		{
			return WithStoreAsync (store => {
				if (store.Welcomed || Find (store, id).Tokens?.CanUsePlan != true)
					return Task.FromResult (false);

				Save (store with { Welcomed = true });

				return Task.FromResult (true);
			}, cancellationToken);
		}

		/// <summary>
		/// Returns only the selected account's authorized token, rotating near expiry and saving before use.
		/// </summary>
		internal Task<string> AccessAsync (Guid id, CancellationToken cancellationToken)
		{
			return WithStoreAsync (async store => {
				var account = Find (store, id);
				var tokens = account.Tokens ?? throw new ChatGPTException (Localization.Settings.ScoutChatGPTSignIn);

				if (!tokens.CanUsePlan)
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTConsent);

				if (tokens.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds () + 60)
					return tokens.Access;

				if (string.IsNullOrEmpty (tokens.Refresh))
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTSignIn);

				try {
					var result = await RequestTokensAsync (account.ClientId, new Dictionary<string, string> {
						["grant_type"] = "refresh_token", ["refresh_token"] = tokens.Refresh
					}, cancellationToken);

					tokens = ReadTokens (result, tokens.Identity, tokens);
				} catch (ChatGPTException ex) when (ex.Code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
					"refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused") {
					store.Accounts[store.Accounts.IndexOf (account)] = account with { Tokens = null };
					Save (store);
					throw;
				}

				store.Accounts[store.Accounts.IndexOf (account)] = account with { Tokens = tokens };
				Save (store);

				return tokens.CanUsePlan ? tokens.Access : throw new ChatGPTException (Localization.Settings.ScoutChatGPTConsent);
			}, cancellationToken);
		}

		/// <summary>
		/// Stops using the selected session and retains its client mapping. False means remote revocation was not confirmed.
		/// </summary>
		internal Task<bool> SignOutAsync (Guid id, CancellationToken cancellationToken)
		{
			return WithStoreAsync (async store => {
				var account = Find (store, id);

				try {
					if (account.Tokens?.Refresh is not { Length: > 0 } refresh)
						return true;

					for (int attempt = 0; attempt < 2; attempt++) {
						try {
							using var deadline = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
							using var content = new FormUrlEncodedContent (new Dictionary<string, string> {
								["client_id"] = account.ClientId, ["token_type_hint"] = "refresh_token", ["token"] = refresh
							});

							deadline.CancelAfter (TimeSpan.FromSeconds (10));

							using var response = await Http.PostAsync (Issuer + "/api/accounts/oauth/revoke", content, deadline.Token);

							if ((int) response.StatusCode < 500)
								return response.StatusCode == HttpStatusCode.OK;
						} catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) {
							if (cancellationToken.IsCancellationRequested)
								return false;
						}

						if (attempt == 0)
							await Task.Delay (500, cancellationToken);
					}

					return false;
				} finally {
					store.Accounts[store.Accounts.IndexOf (account)] = account with { Tokens = null };
					Save (store);
				}
			}, cancellationToken);
		}
	}
}
