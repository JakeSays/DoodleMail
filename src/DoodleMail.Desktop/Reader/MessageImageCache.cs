// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Caches the downloaded pictures of messages in a disposable SQLite database, and remembers which messages the user has approved.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A message keeps the pictures of its first download, even if the sender replaces the files on the server later. For this reason,
	/// pictures are not shared between messages that refer to the same address.
	/// </para>
	/// <para>
	/// The Message-Id identifies a message, because the IMAP key changes when a message moves to another folder. The sender
	/// chooses the Message-Id, so the HTML has to match as well. Another message with the same ID cannot use the approval.
	/// </para>
	/// <para>
	/// The caller must check the permissions before it displays a picture, and must not store anything from a decrypted message.
	/// An error of the database is logged and otherwise looks like an empty cache.
	/// </para>
	/// </remarks>
	internal sealed class MessageImageCache
	{
		const long Version = 1;
		static readonly TimeSpan UseInterval = TimeSpan.FromDays (1);
		readonly SemaphoreSlim access = new SemaphoreSlim (1);
		readonly TimeProvider clock;
		readonly string path;
		readonly string connectionString;
		long limit;
		bool initialized;

		/// <summary>
		/// Identifies a message by its account, its Message-Id and the hash of its HTML. Local mail has no account, and some messages have no ID.
		/// </summary>
		internal readonly record struct Key (string Account, string MessageId, string Hash);

		/// <summary>
		/// The state of a message from an earlier visit, with its pictures by the hash of their address.
		/// </summary>
		internal sealed record Saved (bool Approved, Dictionary<string, ReaderImage> Images);

		/// <summary>
		/// Selects the application data directory without opening or creating the cache.
		/// </summary>
		/// <param name="directory">The directory for the database file, which may not exist yet.</param>
		/// <param name="limit">The size of the database in bytes that removes older pictures, or 0 to store nothing.</param>
		/// <param name="clock">The clock for the order of removal, or null for the system clock.</param>
		internal MessageImageCache (string directory, long limit, TimeProvider? clock = null)
		{
			this.limit = limit;
			this.clock = clock ?? TimeProvider.System;
			path = Path.Combine (directory, "message-images.db");
			connectionString = new SqliteConnectionStringBuilder {
				DataSource = path, Pooling = false, DefaultTimeout = 2, ForeignKeys = true
			}.ToString ();
		}

		/// <summary>
		/// Creates the key of a message.
		/// </summary>
		/// <param name="account">The IMAP account of the message, or null for local mail.</param>
		/// <param name="messageId">The Message-Id from the header, or null if there is none.</param>
		/// <param name="html">The body as the sender encoded it.</param>
		/// <returns>The same key for every copy of the message in the account.</returns>
		internal static Key MessageKey (Guid? account, string? messageId, AuthoredHtml html)
		{
			return new Key (AccountKey (account), MailSearchPlan.NormalizeMessageId (messageId) ?? string.Empty,
				Convert.ToHexStringLower (SHA256.HashData (html.Bytes)));
		}

		/// <summary>
		/// Hashes the address of a picture without its fragment, which never reaches the server.
		/// </summary>
		/// <param name="uri">The absolute address from the message.</param>
		/// <returns>The key of the picture in <see cref="Saved.Images"/>.</returns>
		internal static string ImageHash (Uri uri)
		{
			return SenderImage.Hash (uri.GetComponents (UriComponents.HttpRequestUrl, UriFormat.UriEscaped));
		}

		static string AccountKey (Guid? account)
		{
			return account?.ToString ("N") ?? string.Empty;
		}

		void Initialize (SqliteConnection db)
		{
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "PRAGMA user_version";

			// A cache in another format is worth less than the code for its conversion.
			if ((long) cmd.ExecuteScalar ()! != Version) {
				cmd.CommandText = $"""
					PRAGMA auto_vacuum=FULL;
					BEGIN;
					DROP TABLE IF EXISTS images;
					DROP TABLE IF EXISTS messages;
					CREATE TABLE messages (
						account TEXT NOT NULL, id TEXT NOT NULL, hash TEXT NOT NULL, approved INTEGER NOT NULL, last_used INTEGER NOT NULL,
						PRIMARY KEY (account, id, hash));
					CREATE TABLE images (
						account TEXT NOT NULL, id TEXT NOT NULL, hash TEXT NOT NULL, uri TEXT NOT NULL, type TEXT NOT NULL, bytes BLOB NOT NULL,
						PRIMARY KEY (account, id, hash, uri),
						FOREIGN KEY (account, id, hash) REFERENCES messages (account, id, hash) ON DELETE CASCADE);
					PRAGMA user_version={Version};
					COMMIT;
					""";
				cmd.ExecuteNonQuery ();
			}

			initialized = true;
		}

		async Task<bool> ExecuteAsync (string action, bool create, Action<SqliteConnection> operation)
		{
			await access.WaitAsync ().ConfigureAwait (false);

			try {
				await Task.Run (() => {
					if (!File.Exists (path)) {
						if (!create)
							return;

						Directory.CreateDirectory (Path.GetDirectoryName (path)!);
						initialized = false;
					}

					using var db = new SqliteConnection (connectionString);

					db.Open ();

					if (!initialized)
						Initialize (db);

					operation (db);
				}).ConfigureAwait (false);

				return true;
			} catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) {
				initialized = false;
				Trace.TraceWarning ("Message image cache {0} failed ({1}).", action, ex.GetType ().Name);
				return false;
			} finally {
				access.Release ();
			}
		}

		static void Bind (SqliteCommand cmd, Key key)
		{
			cmd.Parameters.AddWithValue ("$account", key.Account);
			cmd.Parameters.AddWithValue ("$id", key.MessageId);
			cmd.Parameters.AddWithValue ("$hash", key.Hash);
		}

		Saved? Read (SqliteConnection db, Key key)
		{
			using var cmd = db.CreateCommand ();
			var images = new Dictionary<string, ReaderImage> ();
			long now = clock.GetUtcNow ().UtcTicks;
			long used;
			bool approved;

			Bind (cmd, key);
			cmd.CommandText = "SELECT approved, last_used FROM messages WHERE account=$account AND id=$id AND hash=$hash";

			using (var reader = cmd.ExecuteReader ()) {
				if (!reader.Read ())
					return null;

				approved = reader.GetBoolean (0);
				used = reader.GetInt64 (1);
			}

			cmd.CommandText = "SELECT uri, type, bytes FROM images WHERE account=$account AND id=$id AND hash=$hash";

			using (var reader = cmd.ExecuteReader ()) {
				while (reader.Read ())
					images.Add (reader.GetString (0), new ReaderImage (reader.GetString (1), (byte[]) reader[2]));
			}

			// The order of removal does not need the exact time, so reading a message again rarely writes to the disk.
			if (now - used > UseInterval.Ticks) {
				cmd.CommandText = "UPDATE messages SET last_used=$used WHERE account=$account AND id=$id AND hash=$hash";
				cmd.Parameters.AddWithValue ("$used", now);
				cmd.ExecuteNonQuery ();
			}

			return new Saved (approved, images);
		}

		/// <summary>
		/// Removes the pictures of the messages that were not viewed for the longest time. Approvals take little space and go last.
		/// </summary>
		static void Trim (SqliteConnection db, SqliteTransaction transaction, long limit)
		{
			using var size = db.CreateCommand ();
			using var images = db.CreateCommand ();
			using var messages = db.CreateCommand ();

			// Count live database pages, including indexes, not just the bytes of the pictures.
			size.Transaction = images.Transaction = messages.Transaction = transaction;
			size.CommandText = "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size";

			if ((long) size.ExecuteScalar ()! <= limit)
				return;

			long target = limit / 10 * 9;

			images.CommandText = """
				DELETE FROM images WHERE (account, id, hash) IN (
					SELECT account, id, hash FROM messages AS m
					WHERE EXISTS (SELECT 1 FROM images AS i WHERE i.account=m.account AND i.id=m.id AND i.hash=m.hash)
					ORDER BY last_used, rowid LIMIT 4);
				DELETE FROM messages AS m
				WHERE approved=0 AND NOT EXISTS (SELECT 1 FROM images AS i WHERE i.account=m.account AND i.id=m.id AND i.hash=m.hash);
				""";
			messages.CommandText = "DELETE FROM messages WHERE rowid IN (SELECT rowid FROM messages ORDER BY last_used, rowid LIMIT 256)";

			do {
				if (images.ExecuteNonQuery () == 0 && messages.ExecuteNonQuery () == 0)
					return;
			} while ((long) size.ExecuteScalar ()! > target);
		}

		async Task WriteAsync (Key key, bool approved, string? uri, ReaderImage? image)
		{
			long maximum = Volatile.Read (ref limit);

			if (maximum == 0)
				return;

			await ExecuteAsync ("write", true, db => {
				using var transaction = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = transaction;
				Bind (cmd, key);
				cmd.Parameters.AddWithValue ("$approved", approved);
				cmd.Parameters.AddWithValue ("$used", clock.GetUtcNow ().UtcTicks);
				cmd.CommandText = """
					INSERT INTO messages (account, id, hash, approved, last_used) VALUES ($account, $id, $hash, $approved, $used)
					ON CONFLICT (account, id, hash) DO UPDATE SET approved=max(approved, excluded.approved), last_used=excluded.last_used
					""";
				cmd.ExecuteNonQuery ();

				if (uri != null && image != null) {
					cmd.Parameters.AddWithValue ("$uri", uri);
					cmd.Parameters.AddWithValue ("$type", image.MimeType);
					cmd.Parameters.AddWithValue ("$bytes", image.Bytes);
					cmd.CommandText = "INSERT OR REPLACE INTO images (account, id, hash, uri, type, bytes) VALUES ($account, $id, $hash, $uri, $type, $bytes)";
					cmd.ExecuteNonQuery ();
				}

				Trim (db, transaction, maximum);
				transaction.Commit ();
			}).ConfigureAwait (false);
		}

		/// <summary>
		/// Reads the approval and the pictures of a message.
		/// </summary>
		/// <param name="key">The message that is about to be displayed.</param>
		/// <returns>A task yielding what earlier visits have stored, or null if there is nothing.</returns>
		internal async Task<Saved?> ReadAsync (Key key)
		{
			Saved? saved = null;

			if (Volatile.Read (ref limit) != 0)
				await ExecuteAsync ("read", false, db => saved = Read (db, key)).ConfigureAwait (false);

			return saved;
		}

		/// <summary>
		/// Remembers that the user has downloaded the pictures of a message.
		/// </summary>
		/// <param name="key">The approved message.</param>
		internal Task ApproveAsync (Key key)
		{
			return WriteAsync (key, true, null, null);
		}

		/// <summary>
		/// Stores a downloaded picture, which can remove the pictures of other messages. It does not approve the message.
		/// </summary>
		/// <param name="key">The message that contains the picture.</param>
		/// <param name="uri">The address from the message, before any redirect.</param>
		/// <param name="image">The picture as the server sent it.</param>
		internal Task SaveAsync (Key key, Uri uri, ReaderImage image)
		{
			return WriteAsync (key, false, ImageHash (uri), image);
		}

		/// <summary>
		/// Removes the approvals and pictures of a deleted account.
		/// </summary>
		/// <remarks>
		/// Close its messages first, so that a pending download cannot store another picture.
		/// </remarks>
		/// <param name="account">The deleted account.</param>
		internal Task RemoveAccountAsync (Guid account)
		{
			return ExecuteAsync ("account removal", false, db => {
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "DELETE FROM messages WHERE account=$account";
				cmd.Parameters.AddWithValue ("$account", AccountKey (account));
				cmd.ExecuteNonQuery ();
			});
		}

		/// <summary>
		/// Removes the approvals and pictures of messages that were deleted for good.
		/// </summary>
		/// <param name="account">The IMAP account of the messages, or null for local mail.</param>
		/// <param name="messageIds">The normalized IDs of the messages. Most of them have no pictures in the cache.</param>
		internal Task RemoveMessagesAsync (Guid? account, IReadOnlyCollection<string> messageIds)
		{
			if (messageIds.Count == 0)
				return Task.CompletedTask;

			return ExecuteAsync ("message removal", false, db => {
				using var transaction = db.BeginTransaction ();
				using var cmd = db.CreateCommand ();

				cmd.Transaction = transaction;
				cmd.CommandText = "DELETE FROM messages WHERE account=$account AND id=$id";
				cmd.Parameters.AddWithValue ("$account", AccountKey (account));

				var parameter = cmd.Parameters.Add ("$id", SqliteType.Text);

				foreach (var id in messageIds) {
					parameter.Value = id;
					cmd.ExecuteNonQuery ();
				}

				transaction.Commit ();
			});
		}

		/// <summary>
		/// Lists the local messages in the cache, to find those that do not exist anymore.
		/// </summary>
		/// <returns>A task yielding the Message-Ids, without the messages that have none.</returns>
		internal async Task<List<string>> ReadLocalMessageIdsAsync ()
		{
			var ids = new List<string> ();

			await ExecuteAsync ("listing", false, db => {
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "SELECT DISTINCT id FROM messages WHERE account='' AND id<>''";

				using var reader = cmd.ExecuteReader ();

				while (reader.Read ())
					ids.Add (reader.GetString (0));
			}).ConfigureAwait (false);

			return ids;
		}

		/// <summary>
		/// Removes all approvals and pictures.
		/// </summary>
		/// <returns>A task yielding false if the database could not be changed.</returns>
		internal Task<bool> ClearAsync ()
		{
			return ExecuteAsync ("clearing", false, db => {
				using var cmd = db.CreateCommand ();

				cmd.CommandText = "DELETE FROM messages";
				cmd.ExecuteNonQuery ();
			});
		}

		/// <summary>
		/// Changes the size limit and applies it to the stored pictures.
		/// </summary>
		/// <param name="bytes">The new limit, or 0 to remove everything and store nothing.</param>
		internal Task SetLimitAsync (long bytes)
		{
			Volatile.Write (ref limit, bytes);

			if (bytes == 0)
				return ClearAsync ();

			return ExecuteAsync ("trimming", false, db => {
				using var transaction = db.BeginTransaction ();

				Trim (db, transaction, bytes);
				transaction.Commit ();
			});
		}
	}
}
