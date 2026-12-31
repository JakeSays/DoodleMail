// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Stores remote sender thumbnails in a disposable SQLite database independent of the mail archive.
	/// </summary>
	/// <remarks>
	/// Only rendered images are shared. The caller must check source permissions and message-specific
	/// BIMI eligibility before looking anything up. Local contacts and provider credentials never enter this cache.
	/// </remarks>
	internal sealed class SenderImageCache
	{
		const int Limit = 10 * 1024 * 1024;
		const int Target = 8 * 1024 * 1024;
		readonly SemaphoreSlim access = new SemaphoreSlim (1);
		readonly Dictionary<Key, Saved?> recent = [];
		readonly Dictionary<Key, long> touches = [];
		readonly TimeProvider clock;
		readonly string directory;
		readonly string connectionString;
		bool initialized;

		/// <summary>
		/// Identifies an image by source, hashed identity and, for private photos, the granting account.
		/// </summary>
		internal readonly record struct Key (string Source, string Hash, Guid? Account = null);

		sealed record Saved (SenderImage Image, long RefreshAfter, bool Failed);

		/// <summary>
		/// Selects the application data directory without opening or creating the cache on the UI thread.
		/// </summary>
		internal SenderImageCache (string directory, TimeProvider? clock = null)
		{
			this.directory = directory;
			this.clock = clock ?? TimeProvider.System;
			connectionString = new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "sender-images.db"), Pooling = false, DefaultTimeout = 2
			}.ToString ();
		}

		/// <summary>
		/// Hashes a provider contact ID or normalized address in a distinct namespace.
		/// </summary>
		internal static string ProviderHash (string? id, string address)
		{
			return SenderImage.Hash (id != null ? "contact:" + id : "address:" + address.Trim ().ToLowerInvariant ());
		}

		/// <summary>
		/// Keys domain artwork by URL, keeping message-authorized BIMI separate from favicons.
		/// </summary>
		internal static Key LogoKey (Uri uri, bool brand)
		{
			return new Key (brand ? "bimi" : "favicon", SenderImage.Hash (uri.AbsoluteUri));
		}

		/// <summary>
		/// Collects both ways a badge can refer to an edited provider contact.
		/// </summary>
		internal static void AddContactKeys (HashSet<string> hashes, string id, IEnumerable<string> addresses)
		{
			hashes.Add (ProviderHash (id, string.Empty));

			foreach (var address in addresses) {
				if (!string.IsNullOrWhiteSpace (address))
					hashes.Add (ProviderHash (null, address));
			}
		}

		void Initialize (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = """
				PRAGMA auto_vacuum=FULL;
				CREATE TABLE IF NOT EXISTS images (
					source TEXT NOT NULL, account TEXT NOT NULL, hash TEXT NOT NULL,
					png BLOB, resource TEXT, etag TEXT, modified INTEGER,
					refresh_after INTEGER NOT NULL, failed INTEGER NOT NULL, last_used INTEGER NOT NULL,
					PRIMARY KEY (account, hash, source));
				""";
			cmd.ExecuteNonQuery ();
			initialized = true;
		}

		async Task ExecuteAsync (string action, Action<SqliteConnection> operation, CancellationToken stop)
		{
			await access.WaitAsync (stop).ConfigureAwait (false);

			try {
				await ExecuteLockedAsync (action, operation, stop).ConfigureAwait (false);
			} finally {
				access.Release ();
			}
		}

		async Task ExecuteLockedAsync (string action, Action<SqliteConnection> operation, CancellationToken stop)
		{
			try {
				await Task.Run (() => {
					if (!initialized)
						Directory.CreateDirectory (directory);

					using var db = new SqliteConnection (connectionString);

					db.Open ();

					if (!initialized)
						Initialize (db);

					stop.ThrowIfCancellationRequested ();

					operation (db);
				}, stop).ConfigureAwait (false);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) {
				initialized = false;
				recent.Clear ();
				Trace.TraceWarning ("Sender image cache {0} failed ({1}).", action, ex.GetType ().Name);
			}
		}

		static void Bind (SqliteCommand cmd, Key key)
		{
			cmd.Parameters.AddWithValue ("$source", key.Source);
			cmd.Parameters.AddWithValue ("$account", key.Account?.ToString ("N") ?? string.Empty);
			cmd.Parameters.AddWithValue ("$hash", key.Hash);
		}

		Saved? Read (SqliteConnection db, Key key)
		{
			using var cmd = db.CreateCommand ();

			Bind (cmd, key);
			cmd.CommandText = """
				SELECT png, resource, etag, modified, refresh_after, failed FROM images
				WHERE source=$source AND account=$account AND hash=$hash
				""";

			using var reader = cmd.ExecuteReader ();

			if (!reader.Read ())
				return null;

			var png = reader[0] as byte[];

			if (png != null) {
				using var codec = SKCodec.Create (new MemoryStream (png, false));

				if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.Info.Width is <= 0 or > 96 || codec.Info.Height is <= 0 or > 96) {
					Trace.TraceWarning ("Ignoring invalid sender image thumbnail.");
					return null;
				}
			}

			var modified = reader.IsDBNull (3) ? (DateTimeOffset?) null : DateTimeOffset.FromUnixTimeSeconds (reader.GetInt64 (3));
			var image = new SenderImage (png, reader[1] as string, reader[2] as string, modified);

			return new Saved (image, reader.GetInt64 (4), reader.GetBoolean (5));
		}

		(Key Key, Saved? Entry)? Find (IReadOnlyList<Key> keys, SqliteConnection? db)
		{
			for (int i = 0; i < keys.Count; i++) {
				var key = keys[i];

				if (!recent.TryGetValue (key, out var saved)) {
					if (db == null)
						return null;

					saved = Read (db, key);
					recent[key] = saved;
				}

				// Keep the final miss so the caller can distinguish absence from a failed lookup.
				if (saved?.Image.Png != null || i == keys.Count - 1)
					return (key, saved);
			}

			return null;
		}

		async Task<(Key Key, Saved? Entry)> ReadAsync (IReadOnlyList<Key> keys, bool preview, CancellationToken stop)
		{
			using var timing = ActionTiming.Measure ("sender-images.read", keys.Count);

			await access.WaitAsync (stop).ConfigureAwait (false);

			try {
				// Share a badge's disk probe with its normal lookup and other rows in the viewport.
				var match = Find (keys, null);

				if (match == null) {
					await ExecuteLockedAsync ("read", db => {
						if (recent.Count + keys.Count > 256)
							recent.Clear ();

						match = Find (keys, db);
					}, stop).ConfigureAwait (false);
				}

				stop.ThrowIfCancellationRequested ();

				if (!preview && match is { Entry: not null } hit)
					touches[hit.Key] = clock.GetUtcNow ().UtcTicks;

				return match ?? (keys[^1], null);
			} finally {
				access.Release ();
			}
		}

		/// <summary>
		/// Reads permitted preview candidates together without downloading, renewing or authorizing anything.
		/// </summary>
		/// <remarks>
		/// A confirmed miss permits a parent favicon fallback. An absent row or failed request does not.
		/// </remarks>
		/// <param name="keys">Permitted non-BIMI sources in priority order, ending with the exact favicon if enabled.</param>
		/// <param name="domain">The exact favicon host, or null when domain fallback is disabled.</param>
		/// <param name="stop">Cancels a pending read when permissions change.</param>
		/// <returns>The first available thumbnail and its source, or null if none is cached.</returns>
		internal async Task<(Key Key, byte[] Png)?> PreviewAsync (IReadOnlyList<Key> keys, string? domain, CancellationToken stop)
		{
			if (keys.Count == 0)
				return null;

			var (key, saved) = await ReadAsync (keys, true, stop).ConfigureAwait (false);

			if (key.Source == "favicon" && saved is { Image.Png: null, Failed: false } && domain != null &&
				SenderLogos.FaviconFallback (domain) is { } parent)
				(key, saved) = await ReadAsync ([LogoKey (parent, false)], true, stop).ConfigureAwait (false);

			return saved?.Image.Png is { } png ? (key, png) : null;
		}

		void Write (SqliteConnection db, Key key, Saved saved, CancellationToken stop)
		{
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;

			// Persist recency with the next insertion, before it can trigger LRU eviction.
			cmd.CommandText = "UPDATE images SET last_used=$used WHERE source=$source AND account=$account AND hash=$hash";

			foreach (var (read, used) in touches) {
				Bind (cmd, read);
				cmd.Parameters.AddWithValue ("$used", used);
				cmd.ExecuteNonQuery ();
				cmd.Parameters.Clear ();
			}

			Bind (cmd, key);
			cmd.Parameters.AddWithValue ("$used", clock.GetUtcNow ().UtcTicks);
			cmd.CommandText = """
				INSERT OR REPLACE INTO images (source, account, hash, png, resource, etag, modified, refresh_after, failed, last_used)
				VALUES ($source, $account, $hash, $png, $resource, $etag, $modified, $refresh, $failed, $used)
				""";
			cmd.Parameters.AddWithValue ("$png", (object?) saved.Image.Png ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$resource", (object?) saved.Image.Resource ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$etag", (object?) saved.Image.ETag ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$modified", (object?) saved.Image.Modified?.ToUnixTimeSeconds () ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$refresh", saved.RefreshAfter);
			cmd.Parameters.AddWithValue ("$failed", saved.Failed);
			cmd.ExecuteNonQuery ();

			// Count live database pages, including indexes and negative entries, not just PNG bytes.
			cmd.Parameters.Clear ();
			cmd.CommandText = "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size";

			if ((long) cmd.ExecuteScalar ()! > Limit) {
				recent.Clear ();
				using var trim = db.CreateCommand ();

				trim.Transaction = transaction;
				trim.CommandText = "DELETE FROM images WHERE rowid IN (SELECT rowid FROM images ORDER BY last_used, rowid LIMIT 32)";

				do {
					stop.ThrowIfCancellationRequested ();

					if (trim.ExecuteNonQuery () == 0)
						break;
				} while ((long) cmd.ExecuteScalar ()! > Target);
			}

			stop.ThrowIfCancellationRequested ();
			transaction.Commit ();
			touches.Clear ();
			recent.Remove (key);
		}

		/// <summary>
		/// Removes cached portraits and misses for a deleted account or edited address book.
		/// </summary>
		/// <remarks>
		/// Cancel the old photo session first. Queued writes cannot restore the removed entries.
		/// </remarks>
		/// <param name="account">The account that granted access to these photos.</param>
		/// <param name="hashes">The edited identities, or null to remove all of the account's entries.</param>
		internal Task RemoveAsync (Guid account, IReadOnlyCollection<string>? hashes)
		{
			return ExecuteAsync ("removal", db => {
				using var transaction = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = transaction;
				cmd.CommandText = "DELETE FROM images WHERE account=$account";
				cmd.Parameters.AddWithValue ("$account", account.ToString ("N"));

				if (hashes == null) {
					cmd.ExecuteNonQuery ();
				} else {
					cmd.CommandText += " AND hash=$hash";
					var parameter = cmd.Parameters.Add ("$hash", SqliteType.Text);

					foreach (var hash in hashes) {
						parameter.Value = hash;
						cmd.ExecuteNonQuery ();
					}
				}

				transaction.Commit ();
				recent.Clear ();
			}, CancellationToken.None);
		}

		/// <summary>
		/// Reads a thumbnail or negative result, publishing expired pixels before requesting a replacement.
		/// </summary>
		/// <remarks>
		/// The caller coalesces simultaneous requests for the same key. No connection is held across
		/// a network request. A failed refresh keeps the previous image unless access was refused.
		/// </remarks>
		/// <param name="key">Source-specific key, never a message authentication verdict.</param>
		/// <param name="preview">Displays a stale thumbnail while the refresh is pending.</param>
		/// <param name="fetch">Refreshes the image, optionally revalidating the previous response.</param>
		/// <param name="stop">Cancels pending work when permissions change.</param>
		/// <returns>The usable PNG, if any, and whether the last lookup failed.</returns>
		internal async Task<(byte[]? Png, bool Failed)> GetAsync (Key key, Func<byte[], Task> preview,
			Func<SenderImage?, Task<SenderImage>> fetch, CancellationToken stop)
		{
			var (_, saved) = await ReadAsync ([key], false, stop);

			stop.ThrowIfCancellationRequested ();

			if (saved != null && saved.RefreshAfter > clock.GetUtcNow ().UtcTicks)
				return (saved.Image.Png, saved.Failed);

			if (saved?.Image.Png is { } stale)
				await preview (stale);

			stop.ThrowIfCancellationRequested ();

			SenderImage image;
			bool failed = false;

			try {
				image = await fetch (saved?.Image);
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is JsonException or XmlException or
				ArgumentException or OverflowException or COMException or NotSupportedException) {
				stop.ThrowIfCancellationRequested ();

				Trace.TraceWarning ("Sender image refresh failed for {0} ({1}).", key.Source, ex.GetType ().Name);
				failed = true;

				bool denied = ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } or InvalidOperationException;
				image = !denied && saved != null ? saved.Image : new SenderImage (null);
			}

			var lifetime = failed ? TimeSpan.FromHours (1) : image.Png == null ? TimeSpan.FromDays (1) :
				TimeSpan.FromDays (key.Source is "bimi" or "favicon" ? 30 : 7);
			var updated = new Saved (image, clock.GetUtcNow ().Add (lifetime).UtcTicks, failed);

			await ExecuteAsync ("write", db => Write (db, key, updated, stop), stop);
			stop.ThrowIfCancellationRequested ();

			return (image.Png, failed);
		}
	}
}
