// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using MailKit.Search;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Converts a local search into editable delivery conditions, independent of the search dialect.
	/// </summary>
	internal static class RuleSearch
	{
		/// <summary>
		/// Builds the complete condition tree, applying the message list filter outside the search expression.
		/// </summary>
		/// <remarks>
		/// Folder scope selects where to search, not which POP3 account received a message.
		/// Never weaken a rule by skipping an unsupported operand, even inside a negated group.
		/// </remarks>
		/// <exception cref="FormatException">
		/// The search is invalid or includes criteria that cannot be expressed as rule conditions.
		/// </exception>
		internal static RuleCondition Convert (string text, SearchSyntax syntax, FolderFilter filter)
		{
			var expression = MailSearchPlan.ParseExpression (text, syntax);
			var unsupported = new List<string> ();
			var condition = Convert (expression, syntax, unsupported);

			if (condition == null)
				throw new FormatException (string.Format (Texts.UnsupportedSearch, string.Join (", ", unsupported.Distinct ())));

			return filter switch {
				FolderFilter.All => condition,
				FolderFilter.Unread => new RuleCondition.Group (false, [condition, Negate (new RuleCondition.HasFlag (MessageFlags.Seen))]),
				FolderFilter.Flagged => new RuleCondition.Group (false, [condition, new RuleCondition.HasFlag (MessageFlags.Flagged)]),
				_ => throw new ArgumentOutOfRangeException (nameof (filter))
			};
		}

		static RuleCondition Negate (RuleCondition condition) =>
			condition is RuleCondition.Not not ? not.Operand : new RuleCondition.Not (condition);

		static RuleCondition? Convert (MailSearchExpression expression, SearchSyntax syntax, List<string> unsupported)
		{
			RuleCondition? condition;

			if (expression.Operands.Count > 0) {
				var children = new List<RuleCondition> ();
				int previous = unsupported.Count;

				foreach (var child in expression.Operands) {
					if (Convert (child, syntax, unsupported) is { } converted)
						children.Add (converted);
				}

				if (children.Count != expression.Operands.Count) {
					// A scoped operand's source text alone does not identify its field.
					if (expression.Field != null) {
						unsupported.RemoveRange (previous, unsupported.Count - previous);
						unsupported.Add (expression.Text);
					}

					return null;
				}

				condition = new RuleCondition.Group (expression.MatchAny, [.. children]);
			} else {
				condition = Leaf (expression, syntax);

				if (condition == null) {
					unsupported.Add (expression.Text);
					return null;
				}
			}

			return expression.Negated ? Negate (condition) : condition;
		}

		static RuleCondition? Leaf (MailSearchExpression expression, SearchSyntax syntax)
		{
			if (expression.Value is not { Length: > 0 } value || value.Contains ('\r') || value.Contains ('\n'))
				return null;

			var comparison = expression.IsRegex ? RuleComparison.Regex : RuleComparison.Contains;
			var field = expression.Field?.Name;

			if (expression.Field?.ValueKind == SearchValueKind.Address && !expression.IsRegex && value.Equals ("me", StringComparison.OrdinalIgnoreCase))
				return null;

			switch (field) {
			case null:
				return new RuleCondition.Group (true, [new RuleCondition.Text (RuleField.SubjectOrBody, comparison, value),
					new RuleCondition.Text (RuleField.From, comparison, value)]);
			case "from": return new RuleCondition.Text (RuleField.From, comparison, value);
			case "sender": return new RuleCondition.Text (RuleField.Sender, comparison, value);
			case "replyto": return new RuleCondition.Text (RuleField.ReplyTo, comparison, value);
			case "to": return new RuleCondition.Text (RuleField.To, comparison, value);
			case "cc": return new RuleCondition.Text (RuleField.Cc, comparison, value);
			case "subject": return new RuleCondition.Text (RuleField.Subject, comparison, value);
			case "body": return new RuleCondition.Text (RuleField.Body, comparison, value);
			case "header":
				int colon = value.IndexOf (':');
				return new RuleCondition.Text (RuleField.Header, comparison, value[(colon + 1)..], value[..colon]);
			case "listid":
				if (expression.IsRegex)
					return new RuleCondition.Text (RuleField.ListId, comparison, value);

				return MailingListId.Normalize (value) is { } id ? new RuleCondition.Text (RuleField.ListId, RuleComparison.Is, id) : null;
			case "filename":
				if (!expression.IsRegex && value.Contains ('*')) {
					// Filename search treats '?' literally, unlike the rule wildcard comparison.
					if (value.Contains ('?'))
						return null;

					comparison = RuleComparison.Wildcard;
				}

				return new RuleCondition.Text (RuleField.AttachmentName, comparison, value);
			case "ext":
				return new RuleCondition.Text (RuleField.Extension, expression.IsRegex ? comparison : RuleComparison.Is, value);
			case "mimetype":
				if (!expression.IsRegex && value.EndsWith ('*'))
					return new RuleCondition.Text (RuleField.MimeType, RuleComparison.StartsWith, value[..^1]);

				return new RuleCondition.Text (RuleField.MimeType, expression.IsRegex ? comparison : RuleComparison.Is, value);
			case "larger" or "smaller" or "messagesize" or "older_than" or "newer_than":
				return Range (expression, syntax);
			case "after" or "before" or "received" or "sent":
				// A relative calendar period must not become a fixed date at rule creation.
				return value.Any (char.IsLetter) ? null : Range (expression, syntax);
			case "is" or "has":
				return State (value.ToLowerInvariant ());
			case string name when expression.Field?.ValueKind == SearchValueKind.Boolean && State (name) is { } state:
				return value.ToLowerInvariant () is "no" or "false" ? Negate (state) : state;
			default:
				return null;
			}
		}

		static RuleCondition? State (string name) => name switch {
			"read" => new RuleCondition.HasFlag (MessageFlags.Seen),
			"unread" => Negate (new RuleCondition.HasFlag (MessageFlags.Seen)),
			"starred" or "flagged" => new RuleCondition.HasFlag (MessageFlags.Flagged),
			"unstarred" or "unflagged" => Negate (new RuleCondition.HasFlag (MessageFlags.Flagged)),
			"answered" => new RuleCondition.HasFlag (MessageFlags.Answered),
			"unanswered" => Negate (new RuleCondition.HasFlag (MessageFlags.Answered)),
			"attachment" or "hasattachment" => new RuleCondition.HasAttachments (),
			"signed" => new RuleCondition.Signed (),
			"encrypted" => new RuleCondition.Encrypted (),
			_ => null
		};

		static RuleCondition? Range (MailSearchExpression expression, SearchSyntax syntax)
		{
			// Reuse the planner's units and calendar boundaries, but apply negation only in the tree.
			SearchQuery? query;

			try {
				query = MailSearchPlan.Parse (expression.Text, syntax).WithAttachments;
			} catch (UnsupportedSearchOperatorException) {
				return null;
			}

			if (query is UnarySearchQuery { Term: SearchTerm.Not } not)
				query = not.Operand;

			bool sent = expression.Field?.Name == "sent";

			if (query is BinarySearchQuery { Term: SearchTerm.And, Left: DateSearchQuery start, Right: DateSearchQuery end })
				return new RuleCondition.Date (sent, DateOnly.FromDateTime (start.Date), DateOnly.FromDateTime (end.Date).AddDays (-1));

			if (query is DateSearchQuery date) {
				var day = DateOnly.FromDateTime (date.Date);

				return date.Term switch {
					SearchTerm.SentOn or SearchTerm.DeliveredOn => new RuleCondition.Date (sent, day, day),
					SearchTerm.SentSince or SearchTerm.DeliveredAfter => new RuleCondition.Date (sent, day, null),
					SearchTerm.SentBefore or SearchTerm.DeliveredBefore when day > DateOnly.MinValue => new RuleCondition.Date (sent, null, day.AddDays (-1)),
					_ => null
				};
			}

			if (query is not NumericSearchQuery number)
				return null;

			return number.Term switch {
				SearchTerm.LargerThan when number.Value < long.MaxValue => new RuleCondition.Size ((long) number.Value + 1, null),
				SearchTerm.SmallerThan when number.Value > 0 => new RuleCondition.Size (null, (long) number.Value - 1),
				SearchTerm.Older => new RuleCondition.Age (TimeSpan.FromSeconds ((long) number.Value), null),
				SearchTerm.Younger => new RuleCondition.Age (null, TimeSpan.FromSeconds ((long) number.Value)),
				_ => null
			};
		}
	}
}
