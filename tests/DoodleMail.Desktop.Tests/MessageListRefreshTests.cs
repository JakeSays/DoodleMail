// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class MessageListRefreshTests
	{
		static InboxRow Summary (Guid key, uint validity = 17)
		{
			return new InboxRow (key, new UniqueId (validity, 42), MessageHeaders.FromEnvelope (null), null, true, null) {
				ThreadReferences = ["root@example.org"]
			};
		}

		/// <summary>
		/// A full envelope cache and even a previous inventory with the right count cannot
		/// replace the UID inventory of the live mailbox window.
		/// </summary>
		[Test]
		public async Task CachedEnvelopesStillNeedCurrentMailboxPositions ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var directory = ImapInbox.DirectoryFor (account);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			Assert.That (Directory.Exists (directory), Is.False);
			listener.Start ();
			var peer = AgentTests.ServeMessageAsync (listener, wire, stop.Token);

			try {
				using var client = new ImapClient ();
				Guid key;

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);

				using (var lease = ImapInbox.OpenFlagJournal (account, stop.Token)) {
					var cache = lease.Account;

					await cache.DiscoverFoldersAsync (client, stop.Token);
					key = cache.GetFolders ().Single (folder => folder.FullName == "INBOX").Key;
					await cache.RefreshFirstPageAsync (client, key, [OrderBy.Index], 1, stop.Token);
					Assert.That (cache.GetCachedEnvelopeCount (key), Is.EqualTo (client.Inbox.Count));
				}

				new MailboxPositions (directory, key, 17, 1, 3).SaveSnapshot ([1, 0, 0, 0]);

				var result = await ImapInbox.OpenMailboxOrderAsync (account, _ => Task.FromResult (client), "INBOX", true, stop.Token);
				var readCached = result.ReadCachedRangeAsync!;

				Assert.That (result.NeedsUidInventory, Is.True);
				Assert.That (await readCached (0, 1, stop.Token), Is.Empty);

				new MailboxPositions (directory, key, 17, 1, 2).SaveSnapshot ([1, 0, 0, 0]);

				var rows = await readCached (0, 1, stop.Token);
				var reopened = await ImapInbox.OpenMailboxOrderAsync (account, _ => Task.FromResult (client), "INBOX", true, stop.Token);

				Assert.That (((InboxRow) rows[0]).Uid, Is.EqualTo (new UniqueId (17, 1)));
				Assert.That (reopened.NeedsUidInventory, Is.False);
				Assert.That (wire, Does.Not.Contain ("UID SEARCH ALL"));
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory);

				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		/// <summary>
		/// An unchanged Inbox can enable list cleanup on reopening without starting another header pass.
		/// </summary>
		[Test]
		public async Task ReopeningInboxRestoresVerifiedListCoverageWithoutImapWork ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var directory = ImapInbox.DirectoryFor (account);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			Assert.That (Directory.Exists (directory), Is.False);
			listener.Start ();
			var peer = AgentTests.ServeMessageAsync (listener, wire, stop.Token);

			try {
				using var client = new ImapClient ();
				var progress = new SummaryBackfill ();

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);

				using (var lease = ImapInbox.OpenFlagJournal (account, stop.Token)) {
					var cache = lease.Account;

					await cache.DiscoverFoldersAsync (client, stop.Token);

					var folder = cache.GetFolders ().Single (f => f.FullName == "INBOX");

					await cache.RefreshFirstPageAsync (client, folder.Key, [OrderBy.Index], 1, stop.Token);
				}

				var inbox = client.Inbox;
				var window = (inbox.UidValidity, inbox.Count, inbox.UidNext);
				var initial = ImapInbox.ReadListProgress (account, "INBOX", window, null, stop.Token)!.Value;

				Assert.That (initial.Verified, Is.Zero);
				progress.NeedsPage (inbox);
				progress.Capture ([new UniqueId (17, 1)]);
				progress.Advance (1);
				Assert.That (await ImapInbox.CacheListPageAsync (account, client, inbox, progress, initial, stop.Token), Is.EqualTo (1));

				int before = wire.Count;
				var reopened = ImapInbox.ReadListProgress (account, "INBOX", window, null, stop.Token)!.Value;
				var command = new ListUnsubscribe ("https://example.org/leave", null, "offers.example.org");
				var ids = ImapInbox.FindCachedList (account, "INBOX", (reopened.Folder, reopened.Token), 17, reopened.Verified, command, stop.Token);

				Assert.That (reopened.Verified, Is.EqualTo (1));
				Assert.That (ids, Is.EqualTo (new[] { new UniqueId (17, 1) }));
				Assert.That (ImapInbox.ReadListProgress (account, "INBOX", (17, 1, new UniqueId (17, 3)), null, stop.Token)!.Value.Verified, Is.Zero);
				Assert.That (wire.Count, Is.EqualTo (before));
			} finally {
				await peer;
				MailboxPositions.ReleasePool (directory);

				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		/// <summary>
		/// Hovering replaces the paperclip without moving the flag or shifting actions between rows.
		/// </summary>
		[AvaloniaTest]
		public void AttachmentIndicatorsYieldToQuickActions ()
		{
			var list = new MessageListView ();
			var window = new Window { Content = list, Width = 940, Height = 420 };
			var attached = new ArchiveRow (1, Guid.CreateVersion7 (), "Report", "Pat") { HasAttachments = true, Flagged = true };
			var plain = new ArchiveRow (2, Guid.CreateVersion7 (), "Update", "Pat");

			try {
				list.Resources["ShowFlagQuickAction"] = true;
				list.Resources["DeleteQuickActionVisible"] = true;
				list.Resources["ArchiveQuickActionVisible"] = true;
				list.ItemsSource = new[] { attached, plain };
				window.Show ();

				foreach (bool table in new[] { false, true }) {
					list.SetLayout (table);
					window.UpdateLayout ();
					window.MouseMove (new Point (20, 400));
					window.UpdateLayout ();

					var first = list.Messages.ContainerFromIndex (0)!;
					var second = list.Messages.ContainerFromIndex (1)!;
					var clip = first.GetVisualDescendants ().OfType<Avalonia.Controls.Shapes.Path> ().Single (path => path.Classes.Contains ("paperclip"));
					var flag = first.GetVisualDescendants ().OfType<Button> ().Single (button => button.Classes.Contains ("flag"));
					var otherFlag = second.GetVisualDescendants ().OfType<Button> ().Single (button => button.Classes.Contains ("flag"));
					var x = flag.TranslatePoint (default, window)!.Value.X;

					Assert.That (clip.IsVisible, Is.True, $"Table: {table}, row: {first.Classes}");
					window.MouseMove (first.TranslatePoint (new Rect (first.Bounds.Size).Center, window)!.Value);
					window.UpdateLayout ();
					Assert.That (clip.IsVisible, Is.False);
					Assert.That (flag.TranslatePoint (default, window)!.Value.X, Is.EqualTo (x));

					window.MouseMove (second.TranslatePoint (new Rect (second.Bounds.Size).Center, window)!.Value);
					window.UpdateLayout ();
					Assert.That (clip.IsVisible, Is.True);
					Assert.That (otherFlag.TranslatePoint (default, window)!.Value.X, Is.EqualTo (x));
				}
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// A fresh copy of a summary updates bindings without replacing the selected row.
		/// </summary>
		[AvaloniaTest]
		public void RefreshUpdatesFlagsAndPreviewWithoutRebuildingTheConversation ()
		{
			var list = new MessageListView ();
			var original = Summary (Guid.NewGuid ());
			var rows = new ObservableCollection<InboxRow> { original };
			var fresh = Summary (original.Key);

			list.SetThreaded (true);
			list.ItemsSource = rows;
			list.Messages.SelectedIndex = 0;
			var selected = list.Messages.SelectedItem;

			rows.CollectionChanged += (_, _) => Assert.Fail ("The existing row was replaced.");
			fresh.SetUnread (false);
			fresh.Flagged = true;
			fresh.HasAttachments = true;
			fresh.ApplyExtras (("New preview", null, true));
			list.UpdateVisibleRows (rows, [fresh]);

			Assert.That (list.Messages.SelectedItem, Is.SameAs (selected));
			Assert.That (original.Unread, Is.False);
			Assert.That (original.Flagged, Is.True);
			Assert.That (ConversationRow.StatusOf (original).HasFlag (ConversationStatus.Attached), Is.True);
			Assert.That (original.Preview, Is.EqualTo ("New preview"));
		}

		/// <summary>
		/// A scan that only confirms provisional roots has no rows to regroup.
		/// </summary>
		[AvaloniaTest]
		public async Task CompletingTheScanOnlyRebindsWhenTheThreadChanges ()
		{
			var root = Summary (Guid.NewGuid ()) with { MessageId = "root@example.org", ThreadReferences = [] };
			var reply = Summary (Guid.NewGuid ()) with { Uid = new UniqueId (17, 43), MessageId = "reply@example.org" };
			var list = new MessageListView ();

			list.SetThreaded (true);

			foreach (bool related in new[] { false, true }) {
				var tail = related ? reply : reply with { ThreadReferences = [] };
				var result = new FolderResult (2, (_, _, _) =>
					Task.FromResult<IReadOnlyDictionary<int, object>> (new Dictionary<int, object> { [1] = tail }));

				list.SetConversationSource (result, new Dictionary<int, object> { [0] = root }, ex => throw ex, () => { });
				var initial = list.Messages.ItemsSource;

				await list.ConversationWork;

				Assert.That (list.ConversationIncomplete, Is.False);
				Assert.That (list.Messages.ItemCount, Is.EqualTo (related ? 1 : 2));
				Assert.That (ReferenceEquals (list.Messages.ItemsSource, initial), Is.EqualTo (!related));
				list.ItemsSource = null;
			}
		}

		/// <summary>
		/// A late preview page must not overwrite positions from the confirmed snapshot.
		/// </summary>
		[AvaloniaTest]
		public async Task ConfirmingTheViewportRetainsRowsAndReplacesThePageReader ()
		{
			var first = Summary (Guid.NewGuid ());
			var next = Summary (Guid.NewGuid ()) with { Uid = new UniqueId (17, 43) };
			var pending = new TaskCompletionSource<IReadOnlyDictionary<int, object>> ();
			var started = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var confirmed = new FolderResult (2, (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (new Dictionary<int, object> { [1] = next }));
			using var list = new VirtualMessageList (Dispatcher.UIThread, 2, (_, _, _) => {
				started.SetResult ();
				return pending.Task;
			}, ex => throw ex, () => [first], null, new Dictionary<int, object> { [0] = first }, null);
			var changes = new List<int> ();

			list.CollectionChanged += (_, args) => changes.Add (args.NewStartingIndex);
			list.SetViewport (0, 2);
			await started.Task;

			Assert.That (list.TryRefreshInbox (confirmed, new Dictionary<int, object> { [0] = Summary (first.Key, 18) }, ex => throw ex), Is.False);
			Assert.That (list.TryRefreshInbox (confirmed, new Dictionary<int, object> { [0] = Summary (first.Key) }, ex => throw ex), Is.True);
			pending.SetResult (new Dictionary<int, object> { [1] = Summary (Guid.NewGuid ()) });
			await list.ViewportWork;

			Assert.That (list[0], Is.SameAs (first));
			Assert.That (list[1], Is.SameAs (next));
			Assert.That (changes, Is.EqualTo (new[] { 1 }));
		}
	}
}
