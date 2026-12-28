// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class MailRuleWindowTests
	{
		readonly MailAccount account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "me@example.org", "pop.example.org", 995);
		DirectoryInfo root = null!;
		LocalStore archive = null!;
		AccountBook book = null!;

		/// <summary>
		/// Creates a private archive and profile for the headless dialogs.
		/// </summary>
		[SetUp]
		public void SetUp ()
		{
			root = Directory.CreateTempSubdirectory ("doodlemail-rules-");
			archive = new LocalStore (root.FullName);
			book = new AccountBook (root.FullName);
			book.Save (account, [1]);
			archive.ImportPop (account.Id, "1", new MemoryStream ("From: ada@example.org\r\nSubject: Invoice\r\n\r\nBody"u8.ToArray ()));
		}

		/// <summary>
		/// Releases the isolated archive and its temporary files.
		/// </summary>
		[TearDown]
		public void TearDown ()
		{
			archive.Dispose ();
			root.Delete (true);
		}

		static void Click (Button button) => button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));

		/// <summary>
		/// The junk page keeps overrides separate by receiving account and never trains on save.
		/// </summary>
		[AvaloniaTest]
		public void JunkSettingsRejectConflictsAndScopeOverridesToOneAccount ()
		{
			var other = account with { Id = Guid.NewGuid (), Login = "other@example.org" };

			book.Save (other, [2]);

			var settings = new SettingsWindow (book, archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
				(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());

			try {
				settings.Show ();
				settings.MailTab.IsSelected = true;
				settings.JunkNav.IsChecked = true;
				var profiles = settings.JunkAccount.Items.Cast<RuleChoice<Guid?>> ().ToArray ();

				settings.JunkAccount.SelectedItem = profiles.Single (item => item.Value == account.Id);
				Assert.That (settings.JunkControls.IsVisible, Is.True, settings.JunkStatus.Text);
				Assert.That (settings.EnableJunk.IsChecked, Is.False);
				settings.EnableJunk.IsChecked = true;
				settings.RunRulesOnJunk.IsChecked = true;
				settings.TrustedSenders.Text = " ada@example.org \r\nfriend@example.net";
				settings.BlockedSenders.Text = "ADA@example.org";
				Click (settings.SaveJunk);
				Assert.That (settings.JunkStatus.Text, Is.EqualTo (Localization.Rules.InvalidSenders));
				Assert.That (archive.GetJunkSettings (account.Id).Enabled, Is.False);

				settings.BlockedSenders.Text = "spam@example.org";
				Click (settings.SaveJunk);
				settings.JunkAccount.SelectedItem = profiles.Single (item => item.Value == other.Id);
				Assert.That (settings.EnableJunk.IsChecked, Is.False);
				Assert.That (settings.TrustedSenders.Text, Is.Empty);
				settings.JunkAccount.SelectedItem = profiles.Single (item => item.Value == account.Id);
				Assert.That (settings.RunRulesOnJunk.IsChecked, Is.True);
				Assert.That (settings.BlockedSenders.Text, Is.EqualTo ("spam@example.org"));
				Assert.That (archive.GetJunkSettings (account.Id).Trusted, Is.EqualTo (new[] { "ada@example.org", "friend@example.net" }));
				Assert.That (archive.GetJunkTrainingCounts (), Is.EqualTo ((0, 0)));
				Assert.That (archive.ReadPage ().Single ().Unread, Is.True);
			} finally {
				settings.Close ();
			}
		}

		/// <summary>
		/// The rule editor preserves the classification and inclusive percentage bounds.
		/// </summary>
		[AvaloniaTest]
		public async Task JunkPredicatesRoundTripThroughTheEditor ()
		{
			var rule = new MailRule (Guid.NewGuid (), "Review", new RuleCondition.Classification (JunkClassification.Unknown),
				new RuleActions (Flag: true)) { Except = new RuleCondition.JunkProbability (0, 65) };
			var editor = new MailRuleWindow (archive, book, new RuleChoices (book, archive), rule, account.Id);
			var owner = new Window ();

			try {
				owner.Show ();
				var result = editor.ShowDialog<MailRule?> (owner);

				Click (editor.SaveButton);
				var saved = await result.WaitAsync (TimeSpan.FromSeconds (5));

				Assert.That (saved!.When, Is.EqualTo (rule.When));
				Assert.That (saved.Except, Is.EqualTo (rule.Except));
			} finally {
				owner.Close ();
			}
		}

		/// <summary>
		/// The local shortcut uses the current preview and keeps the list filter outside the alternatives.
		/// </summary>
		[AvaloniaTest]
		public async Task SearchRulePreservesGroupsAndNegationThroughTheEditor ()
		{
			var search = new SearchOptionsWindow (string.Empty, SearchSyntax.Gmail, false, default);
			MailRuleWindow? editor = null;
			Task<MailRule?>? result = null;

			try {
				search.Show ();
				Assert.That (search.CreateRuleButton.IsVisible, Is.False);
				search.EnableRuleCreation (FolderFilter.Unread, condition => {
					editor = MailRuleWindow.FromSearch (archive, book, condition);
					result = editor.ShowDialog<MailRule?> (search);
					return result;
				});
				Assert.That (search.CreateRuleButton.IsEnabled, Is.False);
				search.ScopePicker.SelectedValue = SearchScope.AllAccounts;
				Assert.That (search.CreateRuleButton.IsVisible, Is.False);
				search.ScopePicker.SelectedValue = SearchScope.CurrentFolder;
				Assert.That (search.CreateRuleButton.IsVisible, Is.True);

				Click (search.EditQuery);
				search.Preview.Text = "from:ada@example.org -(subject:Cancelled OR has:attachment) OR is:starred";
				Assert.That (search.CreateRuleButton.IsEnabled, Is.True, search.ErrorText.Text);
				Click (search.CreateRuleButton);
				Assert.That (editor, Is.Not.Null, search.ErrorText.Text);
				editor!.RuleName.Text = "Customer invoices";
				editor.FlagState.SelectedIndex = 1;
				Click (editor.SaveButton);
				var rule = await result!.WaitAsync (TimeSpan.FromSeconds (5));

				Assert.That (rule!.AccountId, Is.Null);
				Assert.That (rule.When is RuleCondition.Group { MatchAny: false, Children: [
					RuleCondition.Group { MatchAny: true, Children: [
						RuleCondition.Group { MatchAny: false, Children: [
							RuleCondition.Text { Field: RuleField.From, Value: "ada@example.org" },
							RuleCondition.Not { Operand: RuleCondition.Group { MatchAny: true, Children: [
								RuleCondition.Text { Field: RuleField.Subject, Value: "Cancelled" }, RuleCondition.HasAttachments
							] } }
						] }, RuleCondition.HasFlag { Flag: MessageFlags.Flagged }
					] }, RuleCondition.Not { Operand: RuleCondition.HasFlag { Flag: MessageFlags.Seen } }
				] }, Is.True);
				Assert.That (archive.PreviewRules (book, LocalMailbox.Inbox, null, rule).Matches.Length, Is.EqualTo (1));
				Assert.That (archive.LoadRules (), Is.Empty);
				Assert.That (search.IsVisible, Is.True);
			} finally {
				search.Close ();
			}
		}

		/// <summary>
		/// Unsupported alternatives are identified together, without opening a partial draft.
		/// </summary>
		[AvaloniaTest]
		public void SearchRuleRejectsUnsupportedTermsWithoutChangingTheSearch ()
		{
			const string query = "subject:Invoice -(folder:Sent OR thread:(from:ada)) to:me";
			var search = new SearchOptionsWindow (query, SearchSyntax.Gmail, false, default);

			try {
				search.EnableRuleCreation (FolderFilter.All, _ => throw new AssertionException ("Unexpected partial rule."));
				search.Show ();
				Click (search.CreateRuleButton);
				Assert.That (search.ErrorText.Text, Does.Contain ("folder:Sent").And.Contain ("thread:(from:ada)").And.Contain ("to:me"));
				Assert.That (search.Preview.Text, Is.EqualTo (query));
				Assert.That (search.SearchButton.IsEnabled, Is.True);
			} finally {
				search.Close ();
			}
		}

		/// <summary>
		/// Outlook aliases and strict size limits become typed conditions, not search text.
		/// </summary>
		[Test]
		public void OutlookSearchRuleUsesCanonicalFieldsAndInclusiveBounds ()
		{
			const string query = "content:invoice NOT isread:no hasattachments:false messagesize:>2 KB received:2025-02..2025-03";
			var group = (RuleCondition.Group) RuleSearch.Convert (query, SearchSyntax.Outlook, FolderFilter.All);

			Assert.That (group.Children, Is.EqualTo (new RuleCondition[] {
				new RuleCondition.Text (RuleField.Body, RuleComparison.Contains, "invoice"),
				new RuleCondition.HasFlag (MessageFlags.Seen),
				new RuleCondition.Not (new RuleCondition.HasAttachments ()),
				new RuleCondition.Size (2049, null),
				new RuleCondition.Date (false, new DateOnly (2025, 2, 1), new DateOnly (2025, 3, 31))
			}));
		}

		/// <summary>
		/// Scoped alternatives, literal colons and filename wildcards retain their distinct comparisons.
		/// </summary>
		[Test]
		public void SearchRulePreservesFieldScopesAndMimeComparisons ()
		{
			const string query = "subject:(invoice OR receipt) header:\"X-Tag:order:paid\" filename:*.pdf mimetype:image/* -before:2024/03/01";
			var group = (RuleCondition.Group) RuleSearch.Convert (query, SearchSyntax.Gmail, FolderFilter.All);
			var subjects = (RuleCondition.Group) group.Children[0];

			Assert.That (subjects.MatchAny, Is.True);
			Assert.That (subjects.Children, Is.EqualTo (new RuleCondition[] {
				new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains, "invoice"),
				new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains, "receipt")
			}));
			Assert.That (group.Children.Skip (1), Is.EqualTo (new RuleCondition[] {
				new RuleCondition.Text (RuleField.Header, RuleComparison.Contains, "order:paid", "X-Tag"),
				new RuleCondition.Text (RuleField.AttachmentName, RuleComparison.Wildcard, "*.pdf"),
				new RuleCondition.Text (RuleField.MimeType, RuleComparison.StartsWith, "image/"),
				new RuleCondition.Not (new RuleCondition.Date (false, null, new DateOnly (2024, 2, 29)))
			}));
		}

		/// <summary>
		/// Search-only constructs must not turn into literal text or fixed dates.
		/// </summary>
		[TestCase ("subject:inv*")]
		[TestCase ("query:Receipts")]
		[TestCase ("before:today")]
		[TestCase ("recipient:ada")]
		[TestCase ("smaller:0")]
		public void UnsupportedSearchRuleNamesTheCriterion (string term)
		{
			Assert.That (() => RuleSearch.Convert ("from:ada OR " + term, SearchSyntax.Gmail, FolderFilter.All),
				Throws.TypeOf<FormatException> ().With.Message.Contains (term));
		}

		/// <summary>
		/// The shortcut follows the underlying membership in mixed results, not the view containing it.
		/// </summary>
		[Test]
		public void RuleShortcutRequiresOneEligibleLocalMessageAndAPopAccount ()
		{
			var imap = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var remote = new Location (Destination.Account, imap);
			var inbox = new Location (Destination.Inbox);
			var drafts = new Location (Destination.Local, LocalId: LocalMailbox.Drafts);
			var row = archive.ReadPage ().Single ();
			var localHit = new SearchHit (inbox, "Inbox", row, null);

			Assert.That (MainWindow.RuleSource (row, inbox, true, [account]), Is.SameAs (row));
			Assert.That (MainWindow.RuleSource (localHit, remote, true, [imap, account]), Is.SameAs (row));
			Assert.That (MainWindow.RuleSource (localHit, new Location (Destination.UnifiedInbox), true, [account]), Is.SameAs (row));
			Assert.That (MainWindow.RuleSource (new SearchHit (remote, "IMAP", row, null), inbox, true, [account]), Is.Null);
			Assert.That (MainWindow.RuleSource (new SearchHit (drafts, "Drafts", row, null), inbox, true, [account]), Is.Null);
			Assert.That (MainWindow.RuleSource (row, new Location (Destination.Outbox), true, [account]), Is.Null);
			Assert.That (MainWindow.RuleSource (row, inbox, false, [account]), Is.Null);
			Assert.That (MainWindow.RuleSource (row, inbox, true, [imap]), Is.Null);
		}

		/// <summary>
		/// Manual runs accept one local source in a combined view, never a mixture of folders or providers.
		/// </summary>
		[Test]
		public void RunRulesRequiresOneLocalSourceAcrossSearchHits ()
		{
			var unified = new Location (Destination.UnifiedInbox);
			var inbox = new Location (Destination.Inbox);
			var sent = new Location (Destination.Local, LocalId: LocalMailbox.Sent);
			var remote = new Location (Destination.Account, account with { Provider = MailHost.Other });
			var row = archive.ReadPage ().Single ();
			var hit = new SearchHit (inbox, "Inbox", row, null);

			Assert.That (MainWindow.RuleFolder (hit, unified, [account], [inbox]), Is.EqualTo (inbox));
			Assert.That (MainWindow.RuleFolder (hit, remote, [account], [inbox]), Is.EqualTo (inbox));
			Assert.That (MainWindow.RuleFolder (hit, unified, [account], [inbox, remote]), Is.Null);
			Assert.That (MainWindow.RuleFolder (hit, inbox, [account], [sent, inbox]), Is.Null);
			Assert.That (MainWindow.RuleFolder (row, remote, [account], [remote]), Is.Null);
		}

		/// <summary>
		/// A selection opens directly on its matches and requires confirmation before applying only the retained rows.
		/// </summary>
		[AvaloniaTest]
		public async Task RunRulesLocksThePreviewToTheOriginalSelection ()
		{
			var owner = new Window ();
			var folder = archive.CreateFolder ("Receipts");
			var inbox = archive.GetFolder (LocalMailbox.Inbox);
			var row = archive.ReadPage ().Single ();
			var first = inbox.CopyTo (row.Uid, folder);
			var second = inbox.CopyTo (row.Uid, folder);
			var outside = inbox.CopyTo (row.Uid, folder);
			var rule = new MailRule (Guid.NewGuid (), "Flag", new RuleCondition.AllMessages (), new RuleActions (Flag: true));
			var dialog = new RuleRunWindow (archive, book, new RuleChoices (book, archive), folder.Id, [first, second]);
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				archive.SaveRules ([rule]);
				dialog.PreviewButton.PropertyChanged += (_, e) => {
					if (e.Property == Button.IsEnabledProperty && dialog.PreviewButton.IsEnabled)
						ready.TrySetResult ();
				};
				owner.Show ();
				var result = dialog.ShowDialog<IReadOnlySet<long>?> (owner);

				await ready.Task.WaitAsync (TimeSpan.FromSeconds (10));
				Assert.That (dialog.SourceFolder.IsEnabled, Is.False);
				Assert.That (dialog.Matches.ItemCount, Is.EqualTo (2), dialog.Status.Text);
				Assert.That (dialog.Matches.SelectedItems!.Count, Is.EqualTo (2));
				Assert.That (archive.ReadRuleActivity (), Is.Empty);
				dialog.Matches.SelectedItems.RemoveAt (0);
				Click (dialog.ApplyButton);
				Assert.That (await result.WaitAsync (TimeSpan.FromSeconds (10)), Is.EquivalentTo (new[] { folder.Id }));
				var flags = archive.ReadPage (mailbox: folder.Id).ToDictionary (item => item.Uid, item => item.Flagged);

				Assert.That (flags[first], Is.True);
				Assert.That (flags[second], Is.False);
				Assert.That (flags[outside], Is.False);
				Assert.That (archive.ReadPage ().Single ().Flagged, Is.False);
			} finally {
				owner.Close ();
			}
		}

		/// <summary>
		/// A valid list ID takes precedence over the sender, while the receipt alone sets the account scope.
		/// </summary>
		[AvaloniaTest]
		public async Task MessageRulePrefersTheListAndUsesTheRecordedAccount ()
		{
			using var stream = new MemoryStream ("From: Ada <ada@example.org>\r\nList-Id: News <news.example.org>\r\nTo: other@example.net\r\nSubject: Update\r\n\r\nBody"u8.ToArray ());
			var message = archive.ImportPop (account.Id, "2", stream)!;
			var editor = await MailRuleWindow.FromMessageAsync (archive, book, message.EmailId, CancellationToken.None);
			var owner = new Window ();

			try {
				owner.Show ();
				var result = editor.ShowDialog<MailRule?> (owner);

				editor.FlagState.SelectedIndex = 1;
				Click (editor.SaveButton);
				var rule = await result.WaitAsync (TimeSpan.FromSeconds (5));

				Assert.That (rule!.AccountId, Is.EqualTo (account.Id));
				Assert.That (rule.When, Is.EqualTo (new RuleCondition.Text (RuleField.ListId, RuleComparison.Is, "news.example.org")));
				Assert.That (archive.PreviewRules (book, LocalMailbox.Inbox, rule.AccountId, rule).Matches.Single ().EmailId, Is.EqualTo (message.EmailId));
				Assert.That (archive.LoadRules (), Is.Empty);
				Assert.That (archive.ReadPage ().Any (row => row.Flagged), Is.False);
			} finally {
				owner.Close ();
			}
		}

		/// <summary>
		/// Imported mail offers parsed addresses and subject without inferring a receiving account or using Bcc.
		/// </summary>
		[AvaloniaTest]
		public async Task ImportedMessageOffersEditableConditionsAcrossAllAccounts ()
		{
			using var stream = new MemoryStream ("From: \"Lovelace, Ada\" <ada@example.org>\r\nList-Id: malformed\r\nTo: me@example.org\r\nCc: Staff: team@example.org;\r\nBcc: hidden@example.org\r\nSubject: Update\r\n\r\n"u8.ToArray ());
			var message = archive.Import (stream);
			var editor = await MailRuleWindow.FromMessageAsync (archive, book, message.EmailId, CancellationToken.None);
			var owner = new Window ();

			try {
				owner.Show ();
				var result = editor.ShowDialog<MailRule?> (owner);
				var choices = editor.MessageConditions.Items.Cast<RuleChoice<RuleCondition.Text>> ().ToArray ();
				var domain = new RuleCondition.Text (RuleField.From, RuleComparison.DomainIs, "example.org");

				Assert.That (choices[0].Value, Is.EqualTo (new RuleCondition.Text (RuleField.From, RuleComparison.Is, "ada@example.org")));
				Assert.That (choices.Select (choice => choice.Value), Is.EquivalentTo (new[] {
					choices[0].Value, domain, new RuleCondition.Text (RuleField.ToOrCc, RuleComparison.Is, "me@example.org"),
					new RuleCondition.Text (RuleField.ToOrCc, RuleComparison.Is, "team@example.org"),
					new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains, "Update")
				}));
				editor.RuleName.Text = "Customers";
				editor.MessageConditions.SelectedItem = choices.Single (choice => choice.Value == domain);
				editor.ReadState.SelectedIndex = 1;
				Click (editor.SaveButton);
				var rule = await result.WaitAsync (TimeSpan.FromSeconds (5));

				Assert.That (rule!.AccountId, Is.Null);
				Assert.That (rule.Name, Is.EqualTo ("Customers"));
				Assert.That (rule.When, Is.EqualTo (domain));
			} finally {
				owner.Close ();
			}
		}

		/// <summary>
		/// Both condition and exception groups render the shared toolbar actions with distinct icons.
		/// </summary>
		[AvaloniaTest]
		public void ConditionAndExceptionButtonsShowToolbarIcons ()
		{
			var editor = new MailRuleWindow (archive, book, new RuleChoices (book, archive), null, account.Id);

			try {
				editor.HasExceptions.IsChecked = true;
				editor.Show ();
				editor.UpdateLayout ();

				foreach (var section in new[] { editor.Conditions, editor.Exceptions }) {
					var buttons = section.GetVisualDescendants ().OfType<Button> ().Where (button =>
						Equals (button.Content, Localization.Folders.AddCondition) || Equals (button.Content, Localization.Folders.AddGroup)).ToArray ();

					Assert.That (buttons, Has.Length.EqualTo (2));
					foreach (var button in buttons) {
						Assert.That (button.Theme, Is.SameAs (editor.FindResource ("EditorToolbarButton")));
						Assert.That (button.GetVisualDescendants ().OfType<PathIcon> ().Single ().Data, Is.Not.Null);
					}
				}
			} finally {
				editor.Close ();
			}
		}

		/// <summary>
		/// Editing a filtered list preserves the hidden accounts' positions and never reapplies mail rules.
		/// </summary>
		[AvaloniaTest]
		public async Task FilteredReorderingAndEditingPersistWithoutRunning ()
		{
			var global = new MailRule (Guid.NewGuid (), "All", new RuleCondition.AllMessages (), new RuleActions (MarkRead: true));
			var other = global with { Id = Guid.NewGuid (), AccountId = Guid.NewGuid (), Name = "Other" };
			var when = new RuleCondition.Group (true, [new RuleCondition.Text (RuleField.From, RuleComparison.DomainIs, "example.org"),
				new RuleCondition.Not (new RuleCondition.Group (false, [new RuleCondition.HasAttachments ()]))]);
			var scoped = global with { Id = Guid.NewGuid (), AccountId = account.Id, When = when,
				Except = new RuleCondition.Text (RuleField.Header, RuleComparison.Exists, HeaderName: "X-Skip") };
			var settings = new SettingsWindow (book, archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
				(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());

			try {
				archive.SaveRules ([global, other, scoped]);
				settings.Show ();
				settings.MailTab.IsSelected = true;
				settings.RulesNav.IsChecked = true;
				settings.RuleScope.SelectedIndex = 1;
				Assert.That (settings.RuleList.ItemCount, Is.EqualTo (2), settings.RuleError.Text);
				settings.RuleList.SelectedIndex = 1;
				Click (settings.RuleTop);
				Assert.That (archive.LoadRules ().Select (rule => rule.Id), Is.EqualTo (new[] { scoped.Id, other.Id, global.Id }));

				Click (settings.EditRule);
				var editor = settings.OwnedWindows.OfType<MailRuleWindow> ().Single ();

				editor.RuleName.Text = "Updated";
				Click (editor.SaveButton);
				Assert.That (editor.Error.Text, Is.Null.Or.Empty);
				await Task.Yield ();
				var saved = archive.LoadRules ()[0];

				Assert.That (saved.Name, Is.EqualTo ("Updated"));
				Assert.That (saved.AccountId, Is.EqualTo (account.Id));
				Assert.That (saved.Except, Is.EqualTo (scoped.Except));
				Assert.That (saved.When, Is.InstanceOf<RuleCondition.Group> ());
				var group = (RuleCondition.Group) saved.When;

				Assert.That (group.MatchAny, Is.True);
				Assert.That (group.Children[0], Is.EqualTo (when.Children[0]));
				Assert.That (group.Children[1] is RuleCondition.Not { Operand: RuleCondition.Group { Children: [RuleCondition.HasAttachments] } }, Is.True);
				Assert.That (archive.ReadPage ().Single ().Unread, Is.True);
				Assert.That (settings.RuleChanges, Is.Empty);
			} finally {
				settings.Close ();
			}
		}

		/// <summary>
		/// The history shows the committed result after rules change, not a fresh evaluation.
		/// </summary>
		[AvaloniaTest]
		public async Task MessageLogShowsTheResolvedMoveAndIdentifiesRemovedRules ()
		{
			var message = archive.ReadPage ().Single ();
			var folder = archive.CreateFolder ("Receipts");
			var first = new MailRule (Guid.NewGuid (), "First", new RuleCondition.AllMessages (), new RuleActions (LocalMailbox.Sent, Flag: true)) {
				StopProcessing = false
			};
			var last = new MailRule (Guid.NewGuid (), "File", new RuleCondition.AllMessages (), new RuleActions (folder.Id, Flag: false));
			var dialog = new RuleLogWindow (archive, book, null, message.EmailId);
			var loaded = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				archive.SaveRules ([first, last]);
				archive.PreviewRules (book, LocalMailbox.Inbox, null).Apply ([message.Uid]);
				archive.SaveRules ([last with { Name = "Renamed", Actions = new RuleActions (LocalMailbox.Inbox) }]);
				dialog.Status.PropertyChanged += (_, e) => {
					if (e.Property == TextBlock.TextProperty)
						loaded.TrySetResult ();
				};
				dialog.Show ();
				await loaded.Task.WaitAsync (TimeSpan.FromSeconds (10));

				Assert.That (dialog.Entries.ItemCount, Is.EqualTo (1), dialog.Status.Text);
				var row = (RuleLogWindow.ActivityRow) dialog.Entries.Items[0]!;

				Assert.That (row.Subject, Is.EqualTo ("Invoice"));
				Assert.That (row.Rules, Does.Contain (first.Id.ToString ()).And.Contain ("Renamed"));
				Assert.That (row.Result, Is.EqualTo (string.Format (Localization.Rules.MoveTo, folder.FullName)));
				Assert.That (archive.ReadPage (mailbox: folder.Id).Single ().Unread, Is.True);
			} finally {
				dialog.Close ();
			}
		}

		/// <summary>
		/// A broken definition must not prevent inspecting the delivery that fell back to Inbox.
		/// </summary>
		[AvaloniaTest]
		public async Task SettingsLogRemainsAvailableWhenRulesCannotLoad ()
		{
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, "archive.db")};Pooling=False");
			using var cmd = db.CreateCommand ();
			var settings = new SettingsWindow (book, archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
				(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
			var loaded = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				db.Open ();
				cmd.CommandText = "INSERT INTO mail_rules(id,definitions) VALUES (1,'invalid')";
				cmd.ExecuteNonQuery ();
				using var source = new MemoryStream ("Subject: Fallback\r\n\r\nBody"u8.ToArray ());

				new RuleExecutor (archive, book, account).Deliver ("fallback", source);
				settings.Show ();
				settings.MailTab.IsSelected = true;
				settings.RulesNav.IsChecked = true;
				Assert.That (settings.RuleError.Text, Is.Not.Empty);
				Assert.That (settings.ViewRuleLog.IsEffectivelyEnabled, Is.True);
				Click (settings.ViewRuleLog);
				var dialog = settings.OwnedWindows.OfType<RuleLogWindow> ().Single ();

				dialog.Status.PropertyChanged += (_, e) => {
					if (e.Property == TextBlock.TextProperty)
						loaded.TrySetResult ();
				};
				if (dialog.Status.Text == Localization.Rules.LoadingLog)
					await loaded.Task.WaitAsync (TimeSpan.FromSeconds (10));

				Assert.That (dialog.Status.IsVisible, Is.True);
				Assert.That (dialog.Entries.ItemCount, Is.EqualTo (1), dialog.Status.Text);
				var row = (RuleLogWindow.ActivityRow) dialog.Entries.Items[0]!;

				Assert.That (row.Result, Is.EqualTo (Localization.Rules.InboxFallback));
			} finally {
				settings.Close ();
			}
		}

		/// <summary>
		/// A newly created folder of the same name must not be substituted for a deleted destination.
		/// </summary>
		[AvaloniaTest]
		public async Task MissingDestinationRequiresAnExplicitReplacement ()
		{
			var owner = new Window ();
			var folder = archive.CreateFolder ("Receipts");
			var rule = new MailRule (Guid.NewGuid (), "File", new RuleCondition.AllMessages (), new RuleActions (folder.Id));

			try {
				archive.Connect ("localhost");
				folder.Delete ();
				var replacement = archive.CreateFolder ("Receipts");
				var choices = new RuleChoices (book, archive);
				var editor = new MailRuleWindow (archive, book, choices, rule, account.Id);

				owner.Show ();
				var task = editor.ShowDialog<MailRule?> (owner);

				Assert.That (editor.Missing.IsVisible, Is.True);
				Assert.That (editor.MoveFolder.SelectedItem, Is.Null);
				Click (editor.SaveButton);
				Assert.That (task.IsCompleted, Is.False);
				Assert.That (editor.Error.Text, Is.Not.Empty);
				editor.MoveFolder.SelectedItem = choices.Folders.Single (item => item.Value == replacement.Id);
				Assert.That (editor.Missing.IsVisible, Is.False);
				Click (editor.SaveButton);
				var updated = await task;

				Assert.That (updated!.Actions.MoveTo, Is.EqualTo (replacement.Id));
				Assert.That (updated.AccountId, Is.Null);
			} finally {
				owner.Close ();
			}
		}

		/// <summary>
		/// Opening and previewing a folder leaves mail untouched until the user applies the selected matches.
		/// </summary>
		[AvaloniaTest]
		public async Task PreviewRequiresSelectionBeforeApplying ()
		{
			var owner = new Window ();
			var rule = new MailRule (Guid.NewGuid (), "Read", new RuleCondition.AllMessages (), new RuleActions (MarkRead: true));
			var dialog = new RuleRunWindow (archive, book, new RuleChoices (book, archive), account.Id);
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			try {
				archive.SaveRules ([rule]);
				owner.Show ();
				var result = dialog.ShowDialog<IReadOnlySet<long>?> (owner);

				dialog.PreviewButton.PropertyChanged += (_, e) => {
					if (e.Property == Button.IsEnabledProperty && dialog.PreviewButton.IsEnabled)
						ready.TrySetResult ();
				};
				Click (dialog.PreviewButton);
				await ready.Task.WaitAsync (TimeSpan.FromSeconds (10));
				Assert.That (dialog.Matches.ItemCount, Is.EqualTo (1), dialog.Status.Text);
				Assert.That (dialog.ApplyButton.IsEnabled, Is.False);
				Assert.That (archive.ReadPage ().Single ().Unread, Is.True);
				Click (dialog.SelectAllButton);
				Assert.That (dialog.ApplyButton.IsEnabled, Is.True);
				Click (dialog.ApplyButton);
				Assert.That (await result.WaitAsync (TimeSpan.FromSeconds (10)), Is.EquivalentTo (new[] { LocalMailbox.Inbox }));
				Assert.That (archive.ReadPage ().Single ().Unread, Is.False);
			} finally {
				owner.Close ();
			}
		}
	}
}
