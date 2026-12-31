// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MailKit;
using MimeKit;
using MimeKit.Utils;

namespace DoodleMail.Storage {
	/// <summary>
	/// Shares lazy, message-specific data across the conditions in a single evaluation.
	/// </summary>
	internal sealed class RuleMatcher
	{
		readonly CancellationToken cancellationToken;
		readonly RuleMessage input;
		readonly MimeMessage message;
		readonly DateTimeOffset now;
		Dictionary<TextPart, string>? body;

		/// <summary>
		/// Borrows the original message for the duration of a rule run without decoding its body.
		/// </summary>
		internal RuleMatcher (RuleMessage input, DateTimeOffset now, CancellationToken cancellationToken)
		{
			this.input = input;
			message = input.Message;
			this.now = now;
			this.cancellationToken = cancellationToken;
		}

		string? Protection => message.Body == null ? null : MimeSearchQuery.DeclaredProtection (message.Body.ContentType,
			message.Body is Multipart { Count: > 0 } multipart ? multipart[0].ContentType : null);

		DateOnly? SentDate => DateUtils.TryParse (message.Headers[HeaderId.Date], out var sent) ? DateOnly.FromDateTime (sent.Date) : null;

		/// <summary>
		/// Validates a condition tree once and returns a predicate whose null result denotes unavailable data.
		/// </summary>
		internal static Func<RuleMatcher, bool?> Compile (RuleCondition condition)
		{
			return Compile (condition, 0);
		}

		static Func<RuleMatcher, bool?> Compile (RuleCondition condition, int depth)
		{
			if (depth > 64)
				throw new ArgumentException ("Rule conditions are nested too deeply.", nameof (condition));

			switch (condition) {
			case RuleCondition.AllMessages:
				return _ => true;
			case RuleCondition.Group group when !group.Children.IsDefaultOrEmpty:
				var children = group.Children.Select (child => Compile (child, depth + 1)).ToArray ();
				return matcher => matcher.MatchesGroup (children, group.MatchAny);
			case RuleCondition.Not not:
				var operand = Compile (not.Operand, depth + 1);
				return matcher => !operand (matcher);
			case RuleCondition.Text text:
				return CompileText (text);
			case RuleCondition.HasFlag { Flag: MessageFlags.Seen or MessageFlags.Flagged or MessageFlags.Answered } flag:
				return matcher => (matcher.input.Flags & flag.Flag) != 0;
			case RuleCondition.HasAttachments:
				return matcher => matcher.MatchesAttachment (_ => true);
			case RuleCondition.Signed:
				return matcher => matcher.Protection?.StartsWith ("signed", StringComparison.Ordinal);
			case RuleCondition.Encrypted:
				return matcher => matcher.Protection?.EndsWith ("encrypted", StringComparison.Ordinal);
			case RuleCondition.Size size when size.Minimum is not < 0 && size.Maximum is not < 0:
				return Range (size.Minimum, size.Maximum, matcher => matcher.input.Size);
			case RuleCondition.Age age when !(age.Minimum < TimeSpan.Zero || age.Maximum < TimeSpan.Zero):
				return Range (age.Minimum, age.Maximum, matcher => matcher.now - matcher.input.Received);
			case RuleCondition.Date date:
				return Range (date.First, date.Last, matcher => date.Sent ? matcher.SentDate : DateOnly.FromDateTime (matcher.input.Received.LocalDateTime));
			case RuleCondition.Importance importance when importance.Value is >= -1 and <= 1:
				return matcher => MailImportance.Parse (matcher.message.Headers) == importance.Value;
			case RuleCondition.Account account when account.Id != Guid.Empty:
				return matcher => matcher.input.AccountId == account.Id;
			case RuleCondition.Classification classification when Enum.IsDefined (classification.Value):
				return matcher => matcher.input.Verdict is { } verdict ? verdict.Classification == classification.Value : null;
			case RuleCondition.JunkProbability range when range.Minimum is not (< 0 or > 100) && range.Maximum is not (< 0 or > 100):
				return Range<double> (range.Minimum / 100.0, range.Maximum / 100.0, matcher => matcher.input.Verdict?.Probability);
			case RuleCondition.AddressedToMe:
				return matcher => matcher.input.Identities is { } own ? matcher.Addresses (RuleField.ToOrCc).Any (own.Contains) : null;
			case RuleCondition.Contact contact when contact.GroupId == null || !string.IsNullOrWhiteSpace (contact.GroupId):
				return matcher => matcher.input.Contacts?.TryGetValue (contact, out var addresses) == true ?
					matcher.Addresses (RuleField.From).Any (addresses.Contains) : null;
			default:
				throw new ArgumentException ("Invalid or incomplete rule condition.", nameof (condition));
			}
		}

		static Func<RuleMatcher, bool?> Range<T> (T? minimum, T? maximum, Func<RuleMatcher, T?> getValue) where T : struct, IComparable<T>
		{
			if (!minimum.HasValue && !maximum.HasValue || minimum.HasValue && maximum.HasValue && minimum.Value.CompareTo (maximum.Value) > 0)
				throw new ArgumentException ("Expected a nonempty, ordered range.");

			return matcher => getValue (matcher) is T value ?
				(!minimum.HasValue || value.CompareTo (minimum.Value) >= 0) && (!maximum.HasValue || value.CompareTo (maximum.Value) <= 0) : null;
		}

		bool? MatchesGroup (Func<RuleMatcher, bool?>[] children, bool any)
		{
			bool? result = !any;

			foreach (var child in children) {
				cancellationToken.ThrowIfCancellationRequested ();

				var matched = child (this);

				if (matched == any)
					return any;

				if (!matched.HasValue)
					result = null;
			}

			return result;
		}

		static Func<RuleMatcher, bool?> CompileText (RuleCondition.Text text)
		{
			if (!Enum.IsDefined (text.Field))
				throw new ArgumentOutOfRangeException (nameof (text));

			if (text.Field == RuleField.Header) {
				ArgumentException.ThrowIfNullOrWhiteSpace (text.HeaderName);

				if (text.HeaderName.Any (c => c < '!' || c > '~' || c == ':'))
					throw new ArgumentException ("Invalid message header name.", nameof (text));
			} else if (text.HeaderName != null) {
				throw new ArgumentException ("Only a header condition accepts a header name.", nameof (text));
			}

			const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

			ArgumentNullException.ThrowIfNull (text.Value);

			var value = text.Value.Normalize ();

			if (text.Field == RuleField.ListId && text.Comparison == RuleComparison.Is)
				value = MailingListId.Normalize (value) ?? throw new ArgumentException ("Invalid List-Id.", nameof (text));

			if (text.Field == RuleField.Extension && text.Comparison == RuleComparison.Is && value.StartsWith ('.'))
				value = value[1..];

			if (text.Comparison != RuleComparison.Exists)
				ArgumentException.ThrowIfNullOrEmpty (value);

			if (text.Comparison == RuleComparison.DomainIs) {
				if (!IsAddress (text.Field) || Uri.CheckHostName (value) != UriHostNameType.Dns)
					throw new ArgumentException ("Expected a mailbox field and a domain name.", nameof (text));

				value = "@" + value;
			}

			Func<string, bool> matches = text.Comparison switch {
				RuleComparison.Is => candidate => candidate.Equals (value, comparison),
				RuleComparison.Contains => candidate => candidate.Contains (value, comparison),
				RuleComparison.StartsWith => candidate => candidate.StartsWith (value, comparison),
				RuleComparison.EndsWith or RuleComparison.DomainIs => candidate => candidate.EndsWith (value, comparison),
				RuleComparison.Wildcard => RegexSearchQuery.Compile (@"(?s)\A" + Regex.Escape (value).Replace (@"\*", ".*").Replace (@"\?", ".") + @"\z").IsMatch,
				RuleComparison.Regex => RegexSearchQuery.Compile (value).IsMatch,
				RuleComparison.Exists when value.Length == 0 => _ => true,
				_ => throw new ArgumentException ("Invalid comparison for this field.", nameof (text))
			};

			return text.Field switch {
				RuleField.MimeType => matcher => matcher.MatchesPart (part => matches (part.ContentType.MimeType)),
				RuleField.AttachmentName or RuleField.Extension => matcher => matcher.MatchesAttachment (name => MatchesName (name, text.Field, matches)),
				_ => matcher => matcher.MatchesText (text, matches)
			};
		}

		static bool IsAddress (RuleField field) => field is RuleField.From or RuleField.Sender or RuleField.ReplyTo or
			RuleField.To or RuleField.Cc or RuleField.ToOrCc;

		IEnumerable<string> Addresses (RuleField field)
		{
			foreach (var header in message.Headers) {
				bool include = field switch {
					RuleField.From => header.Id == HeaderId.From,
					RuleField.Sender => header.Id == HeaderId.Sender,
					RuleField.ReplyTo => header.Id == HeaderId.ReplyTo,
					RuleField.To => header.Id == HeaderId.To,
					RuleField.Cc => header.Id == HeaderId.Cc,
					RuleField.ToOrCc => header.Id is HeaderId.To or HeaderId.Cc,
					_ => throw new ArgumentOutOfRangeException (nameof (field))
				};

				if (include) {
					foreach (var address in FieldSearchQuery.AddressValues (header, addressOnly: true))
						yield return address.Normalize ();
				}
			}
		}

		bool? MatchesText (RuleCondition.Text text, Func<string, bool> matches)
		{
			if (IsAddress (text.Field))
				return Addresses (text.Field).Any (matches);

			switch (text.Field) {
			case RuleField.Header:
				// MimeKit stores the outer Content-* headers on the root MIME entity.
				var headers = text.HeaderName!.StartsWith ("Content-", StringComparison.OrdinalIgnoreCase) ?
					message.Body?.Headers : message.Headers;

				return headers?.Any (header => header.Field.Equals (text.HeaderName, StringComparison.OrdinalIgnoreCase) && matches (header.Value.Normalize ()));
			case RuleField.ListId:
				return message.Headers.Any (header => header.Id == HeaderId.ListId && MailingListId.FromHeader (header.Value) is { } id && matches (id));
			case RuleField.Subject:
			case RuleField.SubjectOrBody:
				if (message.Headers.Any (header => header.Id == HeaderId.Subject && matches (header.Value.Normalize ())))
					return true;

				if (text.Field == RuleField.Subject)
					return false;

				goto case RuleField.Body;
			case RuleField.Body:
				if (OpaqueContent ())
					return null;

				body ??= new Dictionary<TextPart, string> ();

				foreach (var part in LocalStore.SearchableBodyParts (message, cancellationToken)) {
					if (!body.TryGetValue (part, out var content)) {
						content = FieldSearchQuery.BodyText (part).Normalize ();
						body.Add (part, content);
					}

					if (matches (content))
						return true;
				}

				return false;
			default:
				throw new ArgumentOutOfRangeException (nameof (text));
			}
		}

		bool OpaqueContent ()
		{
			// An opaque S/MIME signature hides the inner text just as encryption does.
			return message.Body == null || Protection is "encrypted" or "signed+encrypted" ||
				Protection == "signed" && message.Body is not Multipart;
		}

		bool? MatchesPart (Func<MimeEntity, bool> matches)
		{
			if (OpaqueContent ())
				return null;

			foreach (var part in message.BodyParts) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (matches (part))
					return true;
			}

			return false;
		}

		bool? MatchesAttachment (Func<string?, bool> matches)
		{
			if (OpaqueContent ())
				return null;

			return VisibleAttachments.Enumerate (message, cancellationToken).Any (attachment => matches (attachment.FileName));
		}

		static bool MatchesName (string? name, RuleField field, Func<string, bool> matches)
		{
			if (string.IsNullOrWhiteSpace (name))
				return false;

			name = name.Trim ().Normalize ();

			if (field == RuleField.Extension) {
				int dot = name.LastIndexOf ('.');

				if (dot < 0 || dot == name.Length - 1)
					return false;

				name = name[(dot + 1)..];
			}

			return matches (name);
		}
	}
}
