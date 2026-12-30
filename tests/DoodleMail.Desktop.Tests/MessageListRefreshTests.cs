// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using MailKit;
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
			fresh.ApplyExtras (("New preview", null, true));
			list.UpdateVisibleRows (rows, [fresh]);

			Assert.That (list.Messages.SelectedItem, Is.SameAs (selected));
			Assert.That (original.Unread, Is.False);
			Assert.That (original.Flagged, Is.True);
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
