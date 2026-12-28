// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Pairs a stable rule value with a localized label for a picker.
	/// </summary>
	internal sealed record RuleChoice<T> (T Value, string Label)
	{
		/// <summary>
		/// Returns only the display label, never the persisted identifier.
		/// </summary>
		public override string ToString () => Label;
	}

	/// <summary>
	/// Resolves stored IDs for the rule list, editor and preview without relying on display names.
	/// </summary>
	internal sealed class RuleChoices
	{
		readonly AccountBook book;
		readonly List<MailAccount> profiles;
		RuleChoice<RuleCondition.Contact>[]? contacts;

		/// <summary>
		/// Gets the receiving accounts, with a separate all-accounts choice.
		/// </summary>
		internal RuleChoice<Guid?>[] Accounts { get; }

		/// <summary>
		/// Gets local filing destinations, excluding the submission queue.
		/// </summary>
		internal RuleChoice<long>[] Folders { get; }

		/// <summary>
		/// Snapshots names for one visit to Settings, leaving deleted IDs unresolved.
		/// </summary>
		internal RuleChoices (AccountBook book, LocalStore archive)
		{
			this.book = book;
			profiles = book.List ();
			Accounts = [new RuleChoice<Guid?> (null, Texts.AllAccounts),
				.. profiles.Where (account => account.Provider == MailHost.Pop3).Select (account => new RuleChoice<Guid?> (account.Id, account.Label))];
			Folders = archive.GetFolders ().Where (folder => folder.Id != LocalMailbox.Outbox)
				.OrderBy (folder => folder.FullName, StringComparer.CurrentCultureIgnoreCase)
				.Select (folder => new RuleChoice<long> (folder.Id, folder.FullName)).ToArray ();
		}

		/// <summary>
		/// Reads available contact books and group membership keys only when a contact condition needs them.
		/// </summary>
		internal RuleChoice<RuleCondition.Contact>[] Contacts ()
		{
			if (contacts != null)
				return contacts;

			var books = new Dictionary<Guid, string> { [Guid.Empty] = Localization.Common.LocalContacts };
			var choices = new List<RuleChoice<RuleCondition.Contact>> ();

			foreach (var profile in profiles) {
				if (profile.Provider is MailHost.Gmail or MailHost.Microsoft365 && book.ReadContactGrant (profile.Id) != null)
					books.Add (profile.Id, profile.Label);
			}

			foreach (var (id, label) in books) {
				choices.Add (new RuleChoice<RuleCondition.Contact> (new RuleCondition.Contact (id), label));

				foreach (var group in book.ListContactGroups (id)) {
					var name = string.Format (group.IsCategory ? Texts.Category : Texts.ContactList, label, group.Name);

					choices.Add (new RuleChoice<RuleCondition.Contact> (new RuleCondition.Contact (id, group.Key), name));
				}
			}

			return contacts = choices.ToArray ();
		}

		/// <summary>
		/// Describes resolved changes relative to the original membership. Manual runs never send alerts.
		/// </summary>
		internal string Summary (long source, MessageFlags original, RuleExecutionPlan plan, bool includeNotification)
		{
			var changed = original ^ plan.Flags;
			var actions = new RuleActions (plan.FolderId == source ? null : plan.FolderId,
				changed.HasFlag (MessageFlags.Seen) ? plan.Flags.HasFlag (MessageFlags.Seen) : null,
				changed.HasFlag (MessageFlags.Flagged) ? plan.Flags.HasFlag (MessageFlags.Flagged) : null,
				includeNotification && plan.SuppressNotification) { CopyTo = plan.CopyTo };
			var summary = Summary (actions, false);

			return summary.Length == 0 ? Texts.NoChange : summary;
		}

		/// <summary>
		/// Formats actions using current folder paths, explicitly identifying missing destinations.
		/// </summary>
		internal string Summary (RuleActions actions, bool stop)
		{
			var parts = new List<string> ();

			if (actions.MoveTo is long move)
				parts.Add (string.Format (Texts.MoveTo, Folder (move)));

			foreach (var copy in actions.CopyTo)
				parts.Add (string.Format (Texts.CopyTo, Folder (copy)));

			if (actions.MarkRead is bool read)
				parts.Add (read ? Localization.Common.MarkAsRead : Localization.Common.MarkAsUnread);

			if (actions.Flag is bool flag)
				parts.Add (flag ? Localization.Shell.Flag : Localization.Shell.ClearFlag);

			if (actions.SuppressNotification)
				parts.Add (Texts.Suppress);

			if (stop)
				parts.Add (Texts.Stop);

			return string.Join (" · ", parts);
		}

		/// <summary>
		/// Gets a folder path, never substituting a folder with the same name for a missing ID.
		/// </summary>
		internal string Folder (long id) => Folders.FirstOrDefault (item => item.Value == id)?.Label ?? string.Format (Texts.MissingFolder, id);

		/// <summary>
		/// Gets the localized classification shared by the rule editor and activity log.
		/// </summary>
		internal static string Classification (JunkClassification value) => value switch {
			JunkClassification.Junk => Localization.Shell.Junk,
			JunkClassification.NotJunk => Texts.NotJunk,
			JunkClassification.Unknown => Texts.Unknown,
			_ => throw new ArgumentOutOfRangeException (nameof (value))
		};

		/// <summary>
		/// Identifies validation, pattern and local data failures to report in the rules UI.
		/// </summary>
		internal static bool IsRuleError (Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or
			SqliteException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException or
			RegexMatchTimeoutException or OverflowException or KeyNotFoundException or MailKit.FolderNotFoundException;
	}
}
