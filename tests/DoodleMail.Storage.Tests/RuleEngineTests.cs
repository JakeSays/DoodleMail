// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class RuleEngineTests
	{
		static readonly DateTimeOffset now = new DateTimeOffset (2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
		static readonly Guid account = Guid.NewGuid ();

		static MailRule Flag (RuleCondition when)
		{
			return new MailRule (Guid.NewGuid (), "Follow up", when, new RuleActions (Flag: true));
		}

		static RuleExecutionPlan Deliver (MimeMessage message, params MailRule[] rules)
		{
			var engine = new RuleEngine (rules);

			return engine.Evaluate (new RuleMessage (message, account, 1024, now), RuleTrigger.Delivery, now);
		}

		[TestCase (false, 21)]
		[TestCase (true, LocalMailbox.Inbox)]
		public void StoppingAfterCustomerRulePreventsInvoiceFiling (bool stop, long expected)
		{
			using var message = new MimeMessage { Subject = "INVOICE for December" };
			var customer = Flag (new RuleCondition.Text (RuleField.From, RuleComparison.DomainIs, "customer.example")) with {
				StopProcessing = stop
			};
			var invoices = new MailRule (Guid.NewGuid (), "Invoices",
				new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains, "invoice"), new RuleActions (MoveTo: 21));

			message.From.Add (new MailboxAddress ("Billing", "billing@CUSTOMER.example"));

			var plan = Deliver (message, customer, invoices);

			Assert.That (plan.FolderId, Is.EqualTo (expected));
			Assert.That (plan.Flags, Is.EqualTo (MessageFlags.Flagged));
			Assert.That (plan.MatchedRules, Is.EqualTo (stop ? new[] { customer.Id } : new[] { customer.Id, invoices.Id }));
		}

		[Test]
		public void LaterRulesSeeOriginalFlagsAndResolveCopiesAgainstFinalDestination ()
		{
			using var message = new MimeMessage ();
			var first = new MailRule (Guid.NewGuid (), "File",
				new RuleCondition.AllMessages (), new RuleActions (MoveTo: 11, MarkRead: true, Flag: true, SuppressNotification: true) {
					CopyTo = [11, 12, 13]
				}) { StopProcessing = false };
			var unread = new RuleCondition.Not (new RuleCondition.HasFlag (MessageFlags.Seen));
			var second = new MailRule (Guid.NewGuid (), "Redirect unread", unread,
				new RuleActions (MoveTo: 12, MarkRead: false, Flag: false) { CopyTo = [13] });
			var engine = new RuleEngine ([first, second, Flag (new RuleCondition.AllMessages ())]);
			var input = new RuleMessage (message, account, 512, now, 10, MessageFlags.Answered);

			var plan = engine.Evaluate (input, RuleTrigger.Manual, now);

			Assert.That (plan.FolderId, Is.EqualTo (12));
			Assert.That (plan.CopyTo, Is.EquivalentTo (new long[] { 11, 13 }));
			Assert.That (plan.Flags, Is.EqualTo (MessageFlags.Answered));
			Assert.That (plan.SuppressNotification, Is.True);
			Assert.That (plan.MatchedRules, Is.EqualTo (new[] { first.Id, second.Id }));
			Assert.That (input.FolderId, Is.EqualTo (10));
			Assert.That (input.Flags, Is.EqualTo (MessageFlags.Answered));
		}

		[Test]
		public void ScopeAndTriggerUseProvenanceRatherThanRecipientHeaders ()
		{
			using var message = new MimeMessage ();
			var all = new RuleCondition.AllMessages ();
			var manual = Flag (all) with { AccountId = account, Triggers = RuleTrigger.Manual };
			var incoming = Flag (all) with { Triggers = RuleTrigger.Delivery };
			var other = Flag (all) with { AccountId = Guid.NewGuid () };
			var engine = new RuleEngine ([Flag (all) with { Enabled = false }, other, manual, incoming]);
			var input = new RuleMessage (message, account, 100, now);

			message.To.Add (new MailboxAddress ("Other account", "other@example.org"));

			Assert.That (engine.Evaluate (input, RuleTrigger.Manual, now).MatchedRules, Is.EqualTo (new[] { manual.Id }));
			Assert.That (engine.Evaluate (input, RuleTrigger.Delivery, now).MatchedRules, Is.EqualTo (new[] { incoming.Id }));
			Assert.That (engine.Evaluate (input with { AccountId = null }, RuleTrigger.Manual, now).MatchedRules, Is.Empty);
		}

		[TestCase ("[MailKit] New pull request", true)]
		[TestCase ("[MailKit] Security advisory", false)]
		[TestCase ("[Other] Pull request", false)]
		public void NestedListRuleAndExceptionAgreeOnPreviewAndDelivery (string subject, bool matches)
		{
			using var message = new MimeMessage { Subject = subject };
			var when = new RuleCondition.Group (false, [
				new RuleCondition.Text (RuleField.ListId, RuleComparison.Is, "<mailkit.github.com>"),
				new RuleCondition.Group (true, [
					new RuleCondition.Text (RuleField.Subject, RuleComparison.StartsWith, "[MailKit]"),
					new RuleCondition.Text (RuleField.Subject, RuleComparison.EndsWith, "MailKit")
				])
			]);
			var rule = Flag (when) with { Except = new RuleCondition.Text (RuleField.Subject, RuleComparison.Regex, @"\bsecurity\b") };
			var engine = new RuleEngine ([rule]);
			var input = new RuleMessage (message, account, 100, now);

			message.Headers.Add ("List-Id", "Development <MailKit.github.com>");

			var preview = engine.Evaluate (input, RuleTrigger.Manual, now);
			var delivery = engine.Evaluate (input, RuleTrigger.Delivery, now);

			Assert.That (preview.MatchedRules.Length, Is.EqualTo (matches ? 1 : 0));
			Assert.That (delivery.MatchedRules, Is.EqualTo (preview.MatchedRules));
			Assert.That (delivery.Flags, Is.EqualTo (preview.Flags));
		}

		[Test]
		public void AddressTestsIgnoreDisplayNamesSubdomainsAndBlindRecipients ()
		{
			using var message = new MimeMessage ();
			var contact = new RuleCondition.Contact (Guid.Empty, "friends");
			var addresses = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "friend@sub.example.org" };
			var input = new RuleMessage (message, account, 123, now) {
				Identities = new HashSet<string> (StringComparer.OrdinalIgnoreCase) { "me@example.org" },
				Contacts = new Dictionary<RuleCondition.Contact, IReadOnlySet<string>> { [contact] = addresses }
			};
			var known = Flag (contact);
			var direct = Flag (new RuleCondition.AddressedToMe ());
			var engine = new RuleEngine ([
				Flag (new RuleCondition.Text (RuleField.From, RuleComparison.DomainIs, "example.org")),
				Flag (new RuleCondition.Text (RuleField.From, RuleComparison.Contains, "billing")),
				Flag (new RuleCondition.Not (new RuleCondition.Contact (Guid.Empty, "unknown"))),
				known, direct
			]);

			message.From.Add (new MailboxAddress ("billing@example.org", "Friend@sub.example.org"));
			message.Bcc.Add (new MailboxAddress ("Me", "me@example.org"));

			Assert.That (engine.Evaluate (input, RuleTrigger.Delivery, now).MatchedRules, Is.EqualTo (new[] { known.Id }));

			message.Cc.Add (new MailboxAddress ("Me", "me@example.org"));
			Assert.That (engine.Evaluate (input, RuleTrigger.Delivery, now).MatchedRules, Is.EqualTo (new[] { known.Id, direct.Id }));
		}

		[Test]
		public void HeaderNegationCoversAllOccurrencesAndDistinguishesEmptyFromMissing ()
		{
			using var message = new MimeMessage ();
			var skip = new RuleCondition.Text (RuleField.Header, RuleComparison.Is, "skip", "x-route");
			var present = Flag (new RuleCondition.Text (RuleField.Header, RuleComparison.Exists, HeaderName: "X-Empty"));
			var missing = Flag (new RuleCondition.Not (new RuleCondition.Text (RuleField.Header, RuleComparison.Exists, HeaderName: "X-Missing")));

			message.Headers.Add ("X-Route", "pass");
			message.Headers.Add ("X-Route", "SKIP");
			message.Headers.Add ("X-Empty", "");

			var plan = Deliver (message, Flag (new RuleCondition.Not (skip)), present, missing);

			Assert.That (plan.MatchedRules, Is.EqualTo (new[] { present.Id, missing.Id }));
		}

		[TestCase (true)]
		[TestCase (false)]
		public void BodyMatchesVisibleTextButNotMarkupOrAttachments (bool explicitAttachment)
		{
			using var message = new MimeMessage {
				Body = new Multipart ("mixed") {
					new TextPart ("html") { Text = "<a href=\"https://hidden.example/\">Monthly report</a>" },
					new TextPart ("plain") { Text = "hidden", FileName = "file-7.TXT", IsAttachment = explicitAttachment }
				}
			};
			var when = new RuleCondition.Group (false, [
				new RuleCondition.Text (RuleField.SubjectOrBody, RuleComparison.Contains, "monthly report"),
				new RuleCondition.Not (new RuleCondition.Text (RuleField.Body, RuleComparison.Contains, "hidden")),
				new RuleCondition.HasAttachments (),
				new RuleCondition.Text (RuleField.Extension, RuleComparison.Is, ".txt"),
				new RuleCondition.Text (RuleField.AttachmentName, RuleComparison.Wildcard, "file-?.t*"),
				new RuleCondition.Text (RuleField.MimeType, RuleComparison.Is, "text/html")
			]);

			Assert.That (Deliver (message, Flag (when)).Flags, Is.EqualTo (MessageFlags.Flagged));
		}

		[Test]
		public void BodyMatchingStopsAtTheFirstMatchingPartAndReusesItsText ()
		{
			using var first = new CountingStream ("First part");
			using var second = new CountingStream ("Second part");
			using var message = new MimeMessage {
				Body = new Multipart ("mixed") {
					new TextPart ("plain") { Content = new MimeContent (first) },
					new TextPart ("plain") { Content = new MimeContent (second) }
				}
			};
			var rule = Flag (new RuleCondition.Text (RuleField.Body, RuleComparison.Contains, "first"));
			var other = Flag (new RuleCondition.Text (RuleField.Body, RuleComparison.EndsWith, "part"));

			// A single decode can include a separate pass to detect the charset.
			Deliver (message, rule);
			int singleDecode = first.BytesRead;
			var plan = Deliver (message, rule, other);

			Assert.That (plan.MatchedRules, Is.EqualTo (new[] { rule.Id, other.Id }));
			Assert.That (singleDecode, Is.Positive);
			Assert.That (first.BytesRead - singleDecode, Is.EqualTo (singleDecode));
			Assert.That (second.BytesRead, Is.Zero);
		}

		sealed class CountingStream : MemoryStream
		{
			/// <summary>
			/// Supplies one ASCII body part and records bytes actually read during rule evaluation.
			/// </summary>
			internal CountingStream (string text) : base (System.Text.Encoding.ASCII.GetBytes (text))
			{
			}

			/// <summary>
			/// Gets the cumulative bytes read, including repeated reads after a seek.
			/// </summary>
			internal int BytesRead { get; private set; }

			/// <summary>
			/// Reads up to the requested byte count and includes the returned bytes in the total.
			/// </summary>
			public override int Read (byte[] buffer, int offset, int count)
			{
				int read = base.Read (buffer, offset, count);

				BytesRead += read;
				return read;
			}
		}

		[Test]
		public void UnknownBodyCannotSatisfyNegationOrClearAnException ()
		{
			using var message = new MimeMessage { Body = new Multipart ("encrypted") };
			var body = new RuleCondition.Text (RuleField.Body, RuleComparison.Contains, "confidential");
			var encrypted = new RuleCondition.Encrypted ();
			var either = Flag (new RuleCondition.Group (true, [body, encrypted]));
			var rules = new[] {
				Flag (new RuleCondition.Not (body)),
				Flag (encrypted) with { Except = body },
				Flag (new RuleCondition.Not (new RuleCondition.Group (false, [body, encrypted]))),
				either
			};

			Assert.That (Deliver (message, rules).MatchedRules, Is.EqualTo (new[] { either.Id }));
		}

		[Test]
		public void RangesUseOriginalSizeSenderDateAndElapsedReceiptTime ()
		{
			using var message = new MimeMessage { Date = new DateTimeOffset (2026, 12, 24, 23, 30, 0, TimeSpan.FromHours (-6)) };
			var day = new DateOnly (2026, 12, 24);
			var when = new RuleCondition.Group (false, [
				new RuleCondition.Date (true, day, day),
				new RuleCondition.Size (1024, 1024),
				new RuleCondition.Age (TimeSpan.FromDays (1), null),
				new RuleCondition.Importance (1)
			]);
			var engine = new RuleEngine ([Flag (when)]);
			var input = new RuleMessage (message, account, 1024, now);

			message.Headers.Add ("X-Priority", "1 (Highest)");

			Assert.That (engine.Evaluate (input, RuleTrigger.Manual, now).MatchedRules, Is.Empty);
			Assert.That (engine.Evaluate (input, RuleTrigger.Manual, now.AddDays (1)).MatchedRules.Length, Is.EqualTo (1));
		}

		[Test]
		public void InvalidRulesAreRejectedBeforeAnyMessageIsEvaluated ()
		{
			var rule = Flag (new RuleCondition.AllMessages ());

			Assert.Throws<ArgumentException> (() => new RuleEngine ([rule, rule]));
			Assert.Throws<ArgumentException> (() => new RuleEngine ([rule with { Actions = new RuleActions (MoveTo: LocalMailbox.Outbox) }]));
			Assert.Throws<ArgumentException> (() => new RuleEngine ([Flag (new RuleCondition.Group (false, []))]));
			Assert.Throws<ArgumentException> (() => new RuleEngine ([Flag (new RuleCondition.Size (200, 100))]));
			Assert.Throws<FormatException> (() => new RuleEngine ([Flag (new RuleCondition.Text (RuleField.Body, RuleComparison.Regex, "(?=unsupported)"))]));
		}
	}
}
