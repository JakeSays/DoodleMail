// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DoodleMail.Storage;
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
