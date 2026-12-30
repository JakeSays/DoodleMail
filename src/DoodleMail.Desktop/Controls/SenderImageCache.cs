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
		readonly TimeProvider clock;
		readonly string directory;
		readonly string connectionString;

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

		async Task ExecuteAsync (string action, Action<SqliteConnection> operation, CancellationToken stop)
		{
			await access.WaitAsync (stop).ConfigureAwait (false);

			try {
				await Task.Run (() => {
					Directory.CreateDirectory (directory);

					using var db = new SqliteConnection (connectionString);
					using var cmd = db.CreateCommand ();

					db.Open ();
					cmd.CommandText = """
						PRAGMA auto_vacuum=FULL;
						CREATE TABLE IF NOT EXISTS images (
							source TEXT NOT NULL, account TEXT NOT NULL, hash TEXT NOT NULL,
							png BLOB, resource TEXT, etag TEXT, modified INTEGER,
							refresh_after INTEGER NOT NULL, failed INTEGER NOT NULL, last_used INTEGER NOT NULL,
							PRIMARY KEY (account, hash, source));
						""";
					cmd.ExecuteNonQuery ();

					stop.ThrowIfCancellationRequested ();

					operation (db);
				}, stop).ConfigureAwait (false);
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Sender image cache {0} failed ({1}).", action, ex.GetType ().Name);
			} finally {
				access.Release ();
			}
		}

		static void Bind (SqliteCommand cmd, Key key, long now)
		{
			cmd.Parameters.AddWithValue ("$source", key.Source);
			cmd.Parameters.AddWithValue ("$account", key.Account?.ToString ("N") ?? string.Empty);
			cmd.Parameters.AddWithValue ("$hash", key.Hash);
			cmd.Parameters.AddWithValue ("$used", now);
		}

		Saved? Read (SqliteConnection db, Key key)
		{
			using var cmd = db.CreateCommand ();

			Bind (cmd, key, clock.GetUtcNow ().UtcTicks);
			cmd.CommandText = """
				UPDATE images SET last_used=$used WHERE source=$source AND account=$account AND hash=$hash
				RETURNING png, resource, etag, modified, refresh_after, failed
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

		void Write (SqliteConnection db, Key key, Saved saved, CancellationToken stop)
		{
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;
			Bind (cmd, key, clock.GetUtcNow ().UtcTicks);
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
			Saved? saved = null;

			await ExecuteAsync ("read", db => saved = Read (db, key), stop);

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
