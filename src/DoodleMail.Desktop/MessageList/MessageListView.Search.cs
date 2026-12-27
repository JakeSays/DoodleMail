// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shares the subject line with a folder pill without narrowing a preview on its own line.
	/// </summary>
	internal sealed class MessageSubjectPanel : Panel
	{
		/// <summary>
		/// Identifies the compact folder label on a realized message row, or null for a single folder.
		/// </summary>
		public static readonly AttachedProperty<string?> LabelProperty =
			AvaloniaProperty.RegisterAttached<MessageSubjectPanel, ListBoxItem, string?> ("Label");

		/// <summary>
		/// Identifies whether the preview follows the subject instead of appearing below it.
		/// </summary>
		public static readonly StyledProperty<bool> InlineProperty =
			AvaloniaProperty.Register<MessageSubjectPanel, bool> (nameof (Inline));

		/// <summary>
		/// Gets or sets whether the preview shares the subject line.
		/// </summary>
		public bool Inline {
			get { return GetValue (InlineProperty); }
			set { SetValue (InlineProperty, value); }
		}

		static MessageSubjectPanel ()
		{
			AffectsMeasure<MessageSubjectPanel> (InlineProperty);
		}

		Control Subject => Children[0];
		Control Preview => Children[1];
		Control Pill => Children[2];

		/// <summary>
		/// Reserves at most one third of the line for the folder, then fits the subject before the inline preview.
		/// </summary>
		protected override Size MeasureOverride (Size availableSize)
		{
			Pill.Measure (availableSize.WithWidth (availableSize.Width / 3));
			Subject.Measure (availableSize.WithWidth (Math.Max (0, availableSize.Width - Pill.DesiredSize.Width)));

			var width = Subject.DesiredSize.Width + Pill.DesiredSize.Width;
			var height = Math.Max (Subject.DesiredSize.Height, Pill.DesiredSize.Height);

			Preview.Measure (Inline ? availableSize.WithWidth (Math.Max (0, availableSize.Width - width)) : availableSize);

			return Inline ? new Size (width + Preview.DesiredSize.Width, Math.Max (height, Preview.DesiredSize.Height)) :
				new Size (Math.Max (width, Preview.DesiredSize.Width), height + Preview.DesiredSize.Height);
		}

		/// <summary>
		/// Aligns the pill to the right of the subject and leaves stacked previews the full column width.
		/// </summary>
		protected override Size ArrangeOverride (Size finalSize)
		{
			double right = Math.Max (0, finalSize.Width - Pill.DesiredSize.Width);
			double width = Inline ? Math.Min (right, Subject.DesiredSize.Width) : right;
			double height = Inline ? finalSize.Height : Math.Max (Subject.DesiredSize.Height, Pill.DesiredSize.Height);

			Subject.Arrange (new Rect (0, 0, width, height));
			Pill.Arrange (new Rect (right, 0, Pill.DesiredSize.Width, height));
			Preview.Arrange (Inline ? new Rect (width, 0, right - width, height) :
				new Rect (0, height, finalSize.Width, Preview.DesiredSize.Height));

			return finalSize;
		}
	}

	public partial class MessageListView
	{
		sealed record ExcerptRequest (ListBoxItem Row, object Item, MailAccount Account, Guid Key, MailSearchHighlights Highlights);

		readonly Dictionary<ListBoxItem, ExcerptRequest> pendingExcerpts = [];
		readonly Dictionary<(Guid Id, long Uid), string> semanticExcerpts = [];
		readonly Dictionary<Location, string> searchFolders = [];
		CancellationTokenSource? readingExcerpts;
		MailAccount? searchAccount;

		/// <summary>
		/// Replaces the current folder's search terms and discards any excerpts from the previous query.
		/// </summary>
		/// <remarks>
		/// Combined results supply their own account and terms. Excerpts belong to realized containers,
		/// not the underlying summaries, which can also appear in an unfiltered view.
		/// </remarks>
		internal void SetSearchHighlights (MailAccount? account, MailSearchHighlights? highlights)
		{
			CancelExcerpts ();
			semanticExcerpts.Clear ();
			searchFolders.Clear ();
			searchAccount = account;
			SetValue (SearchTextBlock.HighlightsProperty, highlights);

			foreach (var row in preparedRows) {
				row.ClearValue (SearchTextBlock.ExcerptProperty);

				// Refreshes can retain current-folder rows without preparing them again.
				if (highlights != null && row.Tag is InboxRow)
					QueueExcerpt (row);
			}
		}

		/// <summary>
		/// Captures folder labels from the search scope before any results arrive.
		/// </summary>
		/// <remarks>
		/// A partial or refined result can contain just one folder even when the search spans several.
		/// Use the tree's leaf names rather than splitting paths that may contain display separators.
		/// </remarks>
		internal void SetSearchFolders (Location[] folders, Func<Location, string> folderName)
		{
			searchFolders.Clear ();

			if (folders.Length < 2)
				return;

			bool multipleAccounts = folders.Any (folder => folder.Account?.Id != folders[0].Account?.Id);

			foreach (var folder in folders) {
				var name = folderName (folder);

				searchFolders[folder] = multipleAccounts ? FolderTreeView.AccountName (folder.Account) + FolderTreeView.DisplaySeparator + name : name;
			}
		}

		/// <summary>
		/// Supplies cached passages before binding the ranked results. Display keys survive
		/// sorting and refinement, including local rows reread from the virtual folder.
		/// </summary>
		internal void SetSemanticExcerpts (IEnumerable<(IFolderEntry Row, string? Excerpt)> matches)
		{
			semanticExcerpts.Clear ();

			foreach (var (row, excerpt) in matches) {
				if (excerpt != null)
					semanticExcerpts.Add (ConversationRow.Key (row), excerpt);
			}
		}

		void CancelExcerpts ()
		{
			pendingExcerpts.Clear ();
			readingExcerpts?.Cancel ();
			readingExcerpts = null;
		}

		void QueueExcerpt (ListBoxItem row)
		{
			if (row.Tag is not { } item || Classes.Contains ("previewOff") || row.GetValue (SearchTextBlock.ExcerptProperty) != null)
				return;

			if (semanticExcerpts.Count != 0 && item is IFolderEntry && semanticExcerpts.TryGetValue (ConversationRow.Key (item), out var excerpt)) {
				row.SetValue (SearchTextBlock.ExcerptProperty, excerpt);
				return;
			}

			var hit = item as SearchHit;
			var account = hit == null ? searchAccount : hit.Folder.Account;
			var highlights = hit == null ? GetValue (SearchTextBlock.HighlightsProperty) : hit.Highlights;

			if (account == null || highlights == null || (hit?.Entry ?? item) is not InboxRow remote ||
				remote.Headers.AccountId != account.Id || remote.MatchingAttachment != null || !highlights.NeedsBodyExcerpt (FormatListText (remote.Preview)))
				return;

			pendingExcerpts[row] = new ExcerptRequest (row, item, account, remote.Key, highlights);

			if (readingExcerpts == null)
				ReadExcerpts ();
		}

		async void ReadExcerpts ()
		{
			using var request = readingExcerpts = new CancellationTokenSource ();
			var token = request.Token;

			try {
				while (pendingExcerpts.Count > 0) {
					// Coalesce a layout pass and skip containers recycled during a fast scroll.
					await Task.Delay (100, token);

					token.ThrowIfCancellationRequested ();

					var batch = pendingExcerpts.Values.ToArray ();

					pendingExcerpts.Clear ();

					foreach (var group in batch.GroupBy (item => item.Account)) {
						var keys = group.Select (item => (item.Key, item.Highlights)).ToArray ();
						Dictionary<Guid, string> excerpts;

						try {
							excerpts = await Task.Run (() => ImapInbox.ReadCachedExcerptsAsync (group.Key, keys, token), token);
						} catch (Exception ex) when (MainWindow.IsConnectionError (ex)) {
							token.ThrowIfCancellationRequested ();
							Trace.TraceWarning ("Cannot read cached search excerpts: {0}", ex.GetType ().Name);
							continue;
						}

						token.ThrowIfCancellationRequested ();

						foreach (var item in group) {
							if (ReferenceEquals (item.Row.Tag, item.Item) && excerpts.TryGetValue (item.Key, out var text))
								item.Row.SetValue (SearchTextBlock.ExcerptProperty, text);
						}
					}
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				// Another search, layout or window lifetime superseded these containers.
			} finally {
				if (readingExcerpts == request)
					readingExcerpts = null;
			}
		}
	}
}
