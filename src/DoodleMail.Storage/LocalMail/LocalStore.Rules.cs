// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;

namespace DoodleMail.Storage {
	public sealed partial class LocalStore
	{
		/// <summary>
		/// Reads the ordered rule definitions, retaining references to folders that no longer exist.
		/// </summary>
		/// <returns>A snapshot independent of later edits.</returns>
		/// <exception cref="InvalidDataException">
		/// The saved rules cannot be decoded or validated.
		/// </exception>
		public MailRule[] LoadRules ()
		{
			return LoadRules (out _);
		}

		/// <summary>
		/// Loads and compiles the same snapshot for use throughout a retrieval.
		/// </summary>
		/// <param name="engine">The validated rules in execution order.</param>
		/// <returns>The definitions used to resolve contact and identity conditions.</returns>
		internal MailRule[] LoadRules (out RuleEngine engine)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT definitions FROM mail_rules WHERE id=1";

			try {
				var rules = cmd.ExecuteScalar () is string json ?
					JsonSerializer.Deserialize (json, RuleJson.Default.MailRuleArray) ?? throw new InvalidDataException ("Missing mail rules.") : [];

				engine = new RuleEngine (rules);

				return rules;
			} catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or NotSupportedException) {
				throw new InvalidDataException ("Cannot read the saved mail rules.", ex);
			}
		}

		/// <summary>
		/// Validates and atomically replaces the ordered rules without processing any archived messages.
		/// </summary>
		/// <param name="rules">Definitions in execution order, including disabled rules.</param>
		public void SaveRules (IEnumerable<MailRule> rules)
		{
			var snapshot = rules.ToArray ();

			_ = new RuleEngine (snapshot);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO mail_rules(id,definitions) VALUES (1,$rules)";
			cmd.Parameters.AddWithValue ("$rules", JsonSerializer.Serialize (snapshot, RuleJson.Default.MailRuleArray));
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Looks up the receiving POP3 account shared by all memberships of an archived message.
		/// </summary>
		/// <param name="emailId">The archive-wide ID, not the MIME Message-Id or a folder UID.</param>
		/// <returns>The recorded account, or null for older downloads and mail of unknown origin.</returns>
		public Guid? GetReceivingAccount (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT account FROM pop_receipts WHERE email=$id";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));

			return cmd.ExecuteScalar () is string account ? Guid.Parse (account) : null;
		}
	}
}
