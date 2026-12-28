// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Reads the receiving account's junk policy, disabled until explicitly enabled.
		/// </summary>
		public JunkSettings GetJunkSettings (Guid account)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT settings FROM junk_settings WHERE account=$account";
			cmd.Parameters.AddWithValue ("$account", account);

			if (cmd.ExecuteScalar () is not string json)
				return new JunkSettings ();

			var settings = JsonSerializer.Deserialize (json, RuleJson.Default.JunkSettings);

			if (settings == null || !ValidSenders (settings))
				throw new InvalidDataException ("Invalid junk filter settings.");

			return settings;
		}

		static bool ValidSenders (JunkSettings settings)
		{
			if (settings.Trusted == null || settings.Blocked == null || settings.Trusted.Intersect (settings.Blocked, StringComparer.OrdinalIgnoreCase).Any ())
				return false;

			return settings.Trusted.Concat (settings.Blocked).All (value => !string.IsNullOrWhiteSpace (value) &&
				MailboxAddress.TryParse (value, out var address) && address.Domain.Length > 0 && address.Address == value);
		}

		/// <summary>
		/// Replaces one account's delivery policy without reclassifying mail or modifying training.
		/// </summary>
		/// <exception cref="ArgumentException">
		/// The account is empty, an entry is not a bare mailbox or an address appears on both lists.
		/// </exception>
		public void SaveJunkSettings (Guid account, JunkSettings settings)
		{
			ArgumentNullException.ThrowIfNull (settings);

			if (account == Guid.Empty || !ValidSenders (settings))
				throw new ArgumentException ("Expected an account and disjoint lists of email addresses.");

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO junk_settings(account,settings) VALUES ($account,$settings)";
			cmd.Parameters.AddWithValue ("$account", account);
			cmd.Parameters.AddWithValue ("$settings", JsonSerializer.Serialize (settings, RuleJson.Default.JunkSettings));
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Gets the number of distinct messages explicitly labeled in this archive, including deleted mail.
		/// </summary>
		public (int Junk, int NotJunk) GetJunkTrainingCounts ()
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			return TrainingCounts (cmd);
		}

		static (int Junk, int NotJunk) TrainingCounts (SqliteCommand cmd)
		{
			cmd.CommandText = "SELECT COUNT(*) FILTER (WHERE junk=1),COUNT(*) FILTER (WHERE junk=0) FROM junk_training";
			using var reader = cmd.ExecuteReader ();

			reader.Read ();
			return (reader.GetInt32 (0), reader.GetInt32 (1));
		}

		/// <summary>
		/// Loads the shared model from a single read snapshot, independent of subsequent corrections.
		/// </summary>
		internal JunkClassifier LoadJunkClassifier (CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction (deferred: true);
			using var cmd = db.CreateCommand ();

			cmd.Transaction = transaction;

			var (junk, good) = TrainingCounts (cmd);
			var classifier = new JunkClassifier (junk, good);

			if (junk == 0 || good == 0)
				return classifier;

			cmd.CommandText = "SELECT token,junk,good FROM junk_tokens WHERE junk+good>=2";

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();
				classifier.AddToken (reader.GetInt64 (0), reader.GetInt32 (1), reader.GetInt32 (2));
			}

			return classifier;
		}

		/// <summary>
		/// Resolves the current top-level Junk Mail folder inside a filing transaction.
		/// </summary>
		internal static long JunkFolderId (SqliteTransaction transaction)
		{
			using var cmd = transaction.Connection!.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT id FROM mailboxes WHERE parent_id IS NULL AND name=$name COLLATE BIRCH_NOCASE";
			cmd.Parameters.AddWithValue ("$name", LocalMailbox.JunkName);

			return (long) (cmd.ExecuteScalar () ?? throw new MailKit.FolderNotFoundException (LocalMailbox.JunkName));
		}

		/// <summary>
		/// Applies explicit Junk or Not junk feedback to one local folder UID, including imported mail.
		/// </summary>
		/// <remarks>
		/// Junk moves the membership to Junk Mail. Not junk restores it to Inbox only if it is in
		/// Junk Mail. All copies share one training label, keyed by the archive-wide email ID.
		/// Repeating a label does not count twice. Corrections transfer the original message's
		/// token counts between classes. Training survives deletion and is never inferred from filing.
		/// Cancellation before commit rolls back both the feedback and any move.
		/// </remarks>
		/// <returns>The resulting folder ID.</returns>
		public long ReportJunk (long source, long uid, bool junk, CancellationToken cancellationToken = default)
		{
			if (source == LocalMailbox.Outbox)
				throw new InvalidOperationException ("Cannot filter the submission queue.");

			cancellationToken.ThrowIfCancellationRequested ();

			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var folder = JunkFolderId (transaction);
			var destination = junk ? folder : source == folder ? LocalMailbox.Inbox : source;

			cmd.Transaction = transaction;
			cmd.CommandText = "SELECT email FROM memberships WHERE mailbox=$source AND uid=$uid AND deleted=0";
			cmd.Parameters.AddWithValue ("$source", source);
			cmd.Parameters.AddWithValue ("$uid", uid);

			var email = cmd.ExecuteScalar () as string ?? throw new KeyNotFoundException ("Unknown local message.");

			cmd.CommandText = "SELECT junk FROM junk_training WHERE email=$email";
			cmd.Parameters.AddWithValue ("$email", email);

			bool? previous = cmd.ExecuteScalar () is long label ? label != 0 : null;

			if (previous != junk) {
				using var file = OpenMessage (Guid.ParseExact (email, "N"));
				using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);
				var tokens = JunkClassifier.Tokens (message, cancellationToken);

				cmd.CommandText = "INSERT OR REPLACE INTO junk_training(email,junk) VALUES ($email,$junk)";
				cmd.Parameters.AddWithValue ("$junk", junk);
				cmd.ExecuteNonQuery ();

				cmd.CommandText = previous.HasValue ?
					"UPDATE junk_tokens SET junk=junk+$delta,good=good-$delta WHERE token=$token" :
					"""
					INSERT INTO junk_tokens(token,junk,good) VALUES ($token,$junk,1-$junk)
					ON CONFLICT(token) DO UPDATE SET junk=junk+excluded.junk,good=good+excluded.good
					""";
				cmd.Parameters.AddWithValue ("$delta", junk ? 1 : -1);
				cmd.Parameters.Add ("$token", SqliteType.Integer);
				cmd.Prepare ();

				foreach (var token in tokens) {
					cancellationToken.ThrowIfCancellationRequested ();

					cmd.Parameters["$token"].Value = token;

					if (cmd.ExecuteNonQuery () != 1)
						throw new InvalidDataException ("Missing junk training data.");
				}
			}

			if (destination != source)
				FileMessage (transaction, source, uid, destination, true);

			cancellationToken.ThrowIfCancellationRequested ();

			transaction.Commit ();
			return destination;
		}
	}
}
