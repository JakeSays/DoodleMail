// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using MailKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Identifies individual decoded values to test, independently of the user's search syntax.
	/// </summary>
	public enum RuleField
	{
		/// <summary>
		/// Author mailboxes.
		/// </summary>
		From,

		/// <summary>
		/// Mailboxes in the explicit Sender header.
		/// </summary>
		Sender,

		/// <summary>
		/// Explicit reply addresses.
		/// </summary>
		ReplyTo,

		/// <summary>
		/// Visible direct recipients.
		/// </summary>
		To,

		/// <summary>
		/// Visible carbon-copy recipients.
		/// </summary>
		Cc,

		/// <summary>
		/// Visible recipients, not the SMTP envelope.
		/// </summary>
		ToOrCc,

		/// <summary>
		/// Decoded subject.
		/// </summary>
		Subject,

		/// <summary>
		/// Visible non-attachment text parts.
		/// </summary>
		Body,

		/// <summary>
		/// The subject or any searchable body part.
		/// </summary>
		SubjectOrBody,

		/// <summary>
		/// Each occurrence of a named outer header.
		/// </summary>
		Header,

		/// <summary>
		/// Bare RFC 2919 identifiers, excluding list display names.
		/// </summary>
		ListId,

		/// <summary>
		/// Filenames of MIME attachments.
		/// </summary>
		AttachmentName,

		/// <summary>
		/// Final filename extensions without the dot.
		/// </summary>
		Extension,

		/// <summary>
		/// Leaf MIME types without parameters.
		/// </summary>
		MimeType
	}

	/// <summary>
	/// Compares a single value, ignoring case. Negate the whole condition for negative tests.
	/// </summary>
	public enum RuleComparison
	{
		/// <summary>
		/// Match a complete value.
		/// </summary>
		Is,

		/// <summary>
		/// Match a substring.
		/// </summary>
		Contains,

		/// <summary>
		/// Match a prefix.
		/// </summary>
		StartsWith,

		/// <summary>
		/// Match a suffix.
		/// </summary>
		EndsWith,

		/// <summary>
		/// Match the exact domain of a parsed mailbox.
		/// </summary>
		DomainIs,

		/// <summary>
		/// Match the entire value with * for any sequence and ? for one character.
		/// </summary>
		Wildcard,

		/// <summary>
		/// Test a bounded non-backtracking regular expression.
		/// </summary>
		Regex,

		/// <summary>
		/// Test presence, including an explicitly empty header.
		/// </summary>
		Exists
	}

	/// <summary>
	/// A structured condition evaluated against one message. Unknown values remain unknown under negation.
	/// </summary>
	[JsonDerivedType (typeof (RuleCondition.AllMessages), "all")]
	[JsonDerivedType (typeof (RuleCondition.Group), "group")]
	[JsonDerivedType (typeof (RuleCondition.Not), "not")]
	[JsonDerivedType (typeof (RuleCondition.Text), "text")]
	[JsonDerivedType (typeof (RuleCondition.HasFlag), "flag")]
	[JsonDerivedType (typeof (RuleCondition.HasAttachments), "attachments")]
	[JsonDerivedType (typeof (RuleCondition.Signed), "signed")]
	[JsonDerivedType (typeof (RuleCondition.Encrypted), "encrypted")]
	[JsonDerivedType (typeof (RuleCondition.Size), "size")]
	[JsonDerivedType (typeof (RuleCondition.Age), "age")]
	[JsonDerivedType (typeof (RuleCondition.Date), "date")]
	[JsonDerivedType (typeof (RuleCondition.Importance), "importance")]
	[JsonDerivedType (typeof (RuleCondition.Account), "account")]
	[JsonDerivedType (typeof (RuleCondition.AddressedToMe), "addressedToMe")]
	[JsonDerivedType (typeof (RuleCondition.Contact), "contact")]
	[JsonDerivedType (typeof (RuleCondition.Classification), "classification")]
	[JsonDerivedType (typeof (RuleCondition.JunkProbability), "junkProbability")]
	public abstract record RuleCondition
	{
		/// <summary>
		/// Matches unconditionally. Empty groups are not implicit catch-all rules.
		/// </summary>
		public sealed record AllMessages : RuleCondition;

		/// <summary>
		/// Matches any child when MatchAny is true, otherwise all children.
		/// </summary>
		public sealed record Group (bool MatchAny, ImmutableArray<RuleCondition> Children) : RuleCondition;

		/// <summary>
		/// Negates one condition, including a whole group or all occurrences of a header.
		/// </summary>
		public sealed record Not (RuleCondition Operand) : RuleCondition;

		/// <summary>
		/// Tests individual values without joining fields. Only Header requires a header name.
		/// </summary>
		public sealed record Text (RuleField Field, RuleComparison Comparison, string Value = "", string? HeaderName = null) : RuleCondition;

		/// <summary>
		/// Tests the original Seen, Flagged or Answered membership flag.
		/// </summary>
		public sealed record HasFlag (MessageFlags Flag) : RuleCondition;

		/// <summary>
		/// Tests for an attachment, including one with no filename.
		/// </summary>
		public sealed record HasAttachments : RuleCondition;

		/// <summary>
		/// Tests for a declared MIME signature, without verifying it.
		/// </summary>
		public sealed record Signed : RuleCondition;

		/// <summary>
		/// Tests for declared MIME encryption, including inside a detached signature.
		/// </summary>
		public sealed record Encrypted : RuleCondition;

		/// <summary>
		/// Matches an inclusive byte range. Omit one bound for an open-ended range.
		/// </summary>
		public sealed record Size (long? Minimum, long? Maximum) : RuleCondition;

		/// <summary>
		/// Matches an inclusive interval since receipt, relative to the evaluation time.
		/// </summary>
		public sealed record Age (TimeSpan? Minimum, TimeSpan? Maximum) : RuleCondition;

		/// <summary>
		/// Matches inclusive calendar dates using the sender's Date header or local receipt date.
		/// </summary>
		public sealed record Date (bool Sent, DateOnly? First, DateOnly? Last) : RuleCondition;

		/// <summary>
		/// Matches low (-1), normal (0) or high (1) importance using the archive's priority rules.
		/// </summary>
		public sealed record Importance (int Value) : RuleCondition;

		/// <summary>
		/// Tests receiving-account provenance, never recipient headers.
		/// </summary>
		public sealed record Account (Guid Id) : RuleCondition;

		/// <summary>
		/// Tests whether a visible To or Cc mailbox is one of the account's own addresses.
		/// </summary>
		public sealed record AddressedToMe : RuleCondition;

		/// <summary>
		/// Matches a From mailbox in an address book or a particular list or category.
		/// Guid.Empty selects Local Contacts. A null group selects the entire address book.
		/// </summary>
		public sealed record Contact (Guid AddressBookId, string? GroupId = null) : RuleCondition;

		/// <summary>
		/// Matches a verdict, including Unknown. Disabled filtering supplies no verdict.
		/// </summary>
		public sealed record Classification (JunkClassification Value) : RuleCondition;

		/// <summary>
		/// Matches an inclusive range of junk percentages from 0 to 100 when the model has a score.
		/// </summary>
		public sealed record JunkProbability (int? Minimum, int? Maximum) : RuleCondition;
	}
}
