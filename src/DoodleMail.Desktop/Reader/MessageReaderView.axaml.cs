// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Frozen;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes the reading pane while no message is selected.
	/// </summary>
	internal enum ReaderPrompt
	{
		SelectMessage,
		Searching,
		NoMatches
	}

	/// <summary>
	/// Displays a message, or a conversation with a card for each of its messages.
	/// </summary>
	/// <remarks>
	/// <para>
	/// All cards share one scroll area. Each open card contains a viewer that neither runs scripts nor opens connections.
	/// External pictures require approval before the app downloads them.
	/// </para>
	/// <para>
	/// While the next message is being prepared, the previous one stays visible but does not react to the mouse.
	/// </para>
	/// </remarks>
	public partial class MessageReaderView : UserControl
	{
		/// <summary>
		/// A message of the conversation with its optional search status and source path.
		/// </summary>
		/// <param name="Entry">The folder entry to summarize.</param>
		/// <param name="Label">The match or context label, or null outside of a search.</param>
		sealed record ReaderCard (IFolderEntry Entry, string? Label);

		readonly Dictionary<(Guid, long), ConversationCard> shown = [];
		/// <summary>
		/// The messages of the conversation that stay open, including the active one unless it is folded.
		/// </summary>
		readonly Dictionary<(Guid, long), OpenedMessage> opened = [];
		readonly Dictionary<(Guid, long), MessagePictures> conversationPictures = [];
		FrozenSet<string> trusted = Preferences.User.TrustedImageHosts.ToFrozenSet (StringComparer.OrdinalIgnoreCase);

		// The selection of the host. The cards follow when its message is ready.
		IFolderEntry? current;
		string? conversation, label;
		ReaderCard[] before = [], after = [];

		// What the card of the current message shows: the message, otherwise its preview or a notice.
		OpenedMessage? active;
		InboxRow? preview;
		string notice = string.Empty;
		bool expanded = true;

		/// <summary>
		/// The card that the user has opened, which stays where the user clicked it.
		/// </summary>
		(Guid, long)? clicked;

		/// <summary>
		/// Whether <see cref="active"/> is on the screen. It is false while the next message is being prepared.
		/// </summary>
		bool displayed;
		/// <summary>
		/// Whether the screen shows a complete message, which can still be the previous one.
		/// </summary>
		bool fullMessageOnScreen;
		readonly HashSet<(Guid? Account, Guid Message)> dismissedWarnings = [];
		readonly Lazy<DkimDnsResolver> authenticationDns = new Lazy<DkimDnsResolver> ();
		CancellationTokenSource? authenticating;
		(Guid? Account, Guid Message)? warningKey;
		Func<Task<Stream>>? originalSource;
		CancellationTokenSource? unlocking;
		ActionTiming? rendering;
		Action? renderEnded;
		int renderVersion;
		bool responsesEnabled;
		int zoomPercent = 100;
		double pendingShift;
		bool movingCards;

		/// <summary>
		/// Creates an empty reading pane.
		/// </summary>
		public MessageReaderView ()
		{
			InitializeComponent ();

			AttachedToVisualTree += (_, _) => {
				App.Current.PaletteChanged += UpdateReaderAppearance;
				UpdateReaderAppearance ();
			};
			DetachedFromVisualTree += (_, _) => {
				App.Current.PaletteChanged -= UpdateReaderAppearance;
				unlocking?.Cancel ();
				authenticating?.Cancel ();
			};
			Cards.LayoutUpdated += (_, _) => FollowCards ();
			Cards.AddHandler (GotFocusEvent, (_, e) => {
				if (e is { NavigationMethod: NavigationMethod.Tab or NavigationMethod.Directional, Source: Control target })
					target.BringIntoView ();
			});
		}

		/// <summary>
		/// Signals a change in the availability of the original message.
		/// </summary>
		/// <remarks>
		/// The host can reevaluate message actions when the reader shows a preview, notice, or full message.
		/// </remarks>
		internal event Action? OriginalChanged;

		/// <summary>
		/// Requests opening one conversation member without expanding the message list.
		/// </summary>
		internal event Action<IFolderEntry>? CardOpened;

		/// <summary>
		/// Requests expansion, cancellation or dismissal of the selected search result's conversation.
		/// </summary>
		internal event Action? SearchContextRequested;

		/// <summary>
		/// Requests a response to a message in the reader. The entry is null for the active message.
		/// </summary>
		internal event Action<ResponseKind, IFolderEntry?>? CardResponse;

		/// <summary>
		/// Requests contact details for the selected header mailbox in its message's account context.
		/// </summary>
		internal event Action<Guid?, MailboxAddress>? RecipientSelected;

		/// <summary>
		/// Signals that the current message body is visible for the first time, not just its preview.
		/// </summary>
		internal event Action? DocumentShown;

		/// <summary>
		/// Signals when the active message is shown, hidden, folded or replaced.
		/// </summary>
		internal event Action? VisibleMessageChanged;

		/// <summary>
		/// Requests that the host open a link activated in the currently visible message.
		/// </summary>
		internal event Action<string>? LinkActivated;

		/// <summary>
		/// Notifies print controls when the reader hides or shows a message.
		/// </summary>
		internal event Action? PrintAvailabilityChanged;

		/// <summary>
		/// Gets whether the reader is displaying the message rather than loading it or showing a notice.
		/// </summary>
		/// <value>True when the body of the current message is shown; a preview or locked message does not qualify.</value>
		internal bool IsDocumentVisible {
			get { return displayed && active?.Body != null; }
		}

		/// <summary>
		/// Gets the message whose body can be retained when a folder refresh changes only its grouping.
		/// </summary>
		/// <value>The current folder entry, or null if there is no active card or its body is not visible.</value>
		internal IFolderEntry? VisibleCard {
			get { return IsDocumentVisible ? current : null; }
		}

		/// <summary>
		/// Gets the prepared message for the active, expanded reader card only.
		/// </summary>
		/// <value>Null during loading, on previews and notices, or while the body is locked or folded.</value>
		internal MessageContent? VisibleMessage {
			get { return IsDocumentVisible && expanded ? active!.Content : null; }
		}

		/// <summary>
		/// Gets or sets the cache with the remote pictures of messages that were displayed earlier.
		/// </summary>
		/// <value>The cache, or null to keep downloaded pictures only in memory.</value>
		internal MessageImageCache? ImageCache { get; set; }

		/// <summary>
		/// Gets or sets the magnification of all message bodies without scaling headers or reader controls.
		/// </summary>
		/// <value>A positive percentage, with 100 representing the default magnification.</value>
		internal int ZoomPercent {
			get { return zoomPercent; }
			set {
				zoomPercent = value;

				UpdateReaderAppearance ();

				// A preview or notice is not part of a body.
				if (!fullMessageOnScreen)
					ShowCards ();
			}
		}

		/// <summary>
		/// Gets the factory for opening the displayed message's original bytes.
		/// </summary>
		/// <remarks>
		/// A preview or status notice has no original stream to open. The caller disposes each stream returned by the factory.
		/// </remarks>
		/// <value>An asynchronous stream factory, or null when no original is available.</value>
		internal Func<Task<Stream>>? OriginalSource {
			get { return originalSource; }
		}

		/// <summary>
		/// Gets the mailing list commands for the message open in the reader.
		/// </summary>
		/// <value>The advertised commands, or null while loading or when none are available.</value>
		internal ListUnsubscribe? Unsubscribe {
			get { return originalSource == null ? null : active?.Content.Headers.Unsubscribe; }
		}

		/// <summary>
		/// Gets whether the original message can be saved.
		/// </summary>
		/// <remarks>
		/// Saving requires a source stream factory, not a rendered body.
		/// </remarks>
		/// <value>True if the reader holds an original-message source.</value>
		internal bool CanSave {
			get { return originalSource != null; }
		}

		/// <summary>
		/// Gets whether the reader is displaying a printable message.
		/// </summary>
		/// <value>True when the body of the current message is visible.</value>
		internal bool CanPrint {
			get { return IsDocumentVisible; }
		}

		double Zoom {
			get { return zoomPercent / 100d; }
		}

		static (Guid, long) Key (IFolderEntry entry)
		{
			return ConversationRow.Key (entry);
		}

		void OnSearchContext (object? sender, RoutedEventArgs e)
		{
			SearchContextRequested?.Invoke ();
		}

		/// <summary>
		/// Shows the available conversation action and progress or match count. A null action hides the bar.
		/// </summary>
		internal void SetSearchContext (string? action, string? status = null)
		{
			SearchContextBar.IsVisible = action != null;
			SearchContextButton.Content = action;
			SearchContextStatus.Text = status;
		}

		/// <summary>
		/// Enables response commands only while the host can use the active message's original source.
		/// </summary>
		/// <param name="enabled">True to allow reply and forward actions in all open cards.</param>
		internal void SetCardResponsesEnabled (bool enabled)
		{
			responsesEnabled = enabled;
			UpdateResponses ();
		}

		void UpdateResponses ()
		{
			foreach (var card in shown.Values)
				card.SetResponsesEnabled (responsesEnabled && IsDocumentVisible);
		}

		/// <summary>
		/// Shows summary cards around the active message; passing no subject restores single-message mode.
		/// </summary>
		/// <remarks>
		/// The two card sequences are captured immediately. When an already visible message joins
		/// a conversation, its rendered body and picture state are retained.
		/// </remarks>
		/// <param name="subject">Conversation heading, or null to show the individual message subject.</param>
		/// <param name="before">Entries above the active message in display order, or null for none.</param>
		/// <param name="after">Entries below the active message in display order, or null for none.</param>
		/// <param name="selected">The active folder membership, or null if no card is selected.</param>
		/// <param name="matches">Display keys of search matches, or null outside search expansion.</param>
		internal void SetConversation (string? subject, IEnumerable<IFolderEntry>? before, IEnumerable<IFolderEntry>? after, IFolderEntry? selected = null,
			IReadOnlySet<(Guid, long)>? matches = null)
		{
			bool changed = selected == null || current == null || Key (current) != Key (selected);

			if (changed || subject == null)
				expanded = true;

			bool joining = !changed && subject != null && conversation == null && IsDocumentVisible;

			current = selected;
			conversation = subject;
			label = selected == null ? null : CardLabel (selected, matches);
			this.before = before?.Select (entry => new ReaderCard (entry, CardLabel (entry, matches))).ToArray () ?? [];
			this.after = after?.Select (entry => new ReaderCard (entry, CardLabel (entry, matches))).ToArray () ?? [];

			if (joining && selected != null && active is { Body: { } body } message) {
				opened[Key (selected)] = message;
				conversationPictures[Key (selected)] = body.Pictures;
			}

			// Otherwise the previous message stays on the screen until the host reports what follows.
			if (!changed || !fullMessageOnScreen)
				ShowCards (joining && matches != null ? 0 : null);

			VisibleMessageChanged?.Invoke ();
		}

		static string? CardLabel (IFolderEntry entry, IReadOnlySet<(Guid, long)>? matches)
		{
			if (matches == null)
				return null;

			string label = matches.Contains (Key (entry)) ? "Match" : "Context";

			return entry is SearchHit hit ? $"{label} · {hit.Path}" : label;
		}

		/// <summary>
		/// Drops the open messages when leaving their folder conversation. Their cards disappear with the next message.
		/// </summary>
		internal void ForgetExpandedCards ()
		{
			opened.Clear ();
			conversationPictures.Clear ();
		}

		/// <summary>
		/// Opens a summary source or unfolds and scrolls to the active card without reloading it.
		/// </summary>
		/// <param name="entry">The conversation member cited by the summary.</param>
		internal void RevealConversationCard (IFolderEntry entry)
		{
			if (VisibleCard is not { } visible || Key (visible) != Key (entry)) {
				CardOpened?.Invoke (entry);
				return;
			}

			var card = shown[Key (visible)];

			if (!expanded)
				OnCardToggled (card);

			MoveCard (card, 0);
		}

		/// <summary>
		/// Gets the original stream factory for a still-expanded conversation member.
		/// </summary>
		/// <remarks>
		/// Lookup does not open the source. The caller must dispose each stream obtained from the factory.
		/// </remarks>
		/// <param name="entry">Folder entry identifying the requested card by membership key.</param>
		/// <returns>The asynchronous stream factory, or null if the message is not open.</returns>
		internal Func<Task<Stream>>? CardSource (IFolderEntry entry)
		{
			return opened.GetValueOrDefault (Key (entry))?.Source;
		}

		/// <summary>
		/// Captures the original body for a reply before the reader can switch messages.
		/// </summary>
		/// <param name="card">The open conversation card, or null for the active message.</param>
		/// <returns>Body markup for Scout to sanitize on request, or empty for missing or encrypted bodies.</returns>
		internal ReadOnlyMemory<char> ReplyBody (IFolderEntry? card)
		{
			var message = card == null ? VisibleMessage : opened.GetValueOrDefault (Key (card))?.Content;

			return message?.BodyMarkup ?? default;
		}

		/// <summary>
		/// Updates the subject, the cards and the notice for the current selection.
		/// </summary>
		/// <remarks>
		/// The active card keeps its place on the screen, whatever changes above it. A card that was not visible before
		/// goes to the top.
		/// </remarks>
		/// <param name="activeTop">The place of the active card in the scroll area, or null for the usual one.</param>
		void ShowCards (double? activeTop = null)
		{
			bool loading = fullMessageOnScreen && !displayed;
			var card = current == null ? null : shown.GetValueOrDefault (Key (current));

			Cards.IsHitTestVisible = !loading;
			UpdateAuthenticationWarning ();

			// Another conversation remains visible until the next message is ready.
			if (loading && card == null)
				return;

			bool hasCards = current != null && (conversation != null || active != null || preview != null || loading);
			double top = activeTop ?? (card is { Bounds.Height: > 0 } ? card.TranslatePoint (default, Scroller)?.Y : null) ?? 0;

			Subject.Text = conversation ?? active?.Content.Headers.Subject ?? preview?.Headers.Subject;
			Subject.IsVisible = hasCards && !string.IsNullOrEmpty (Subject.Text) || conversation != null;
			Subject.MaxLines = conversation != null ? 2 : 0;
			Notice.Text = hasCards ? string.Empty : notice;
			EmptyState.IsVisible = false;

			movingCards = true;

			try {
				UpdateRows (!hasCards ? [] : conversation == null ? [new ReaderCard (current!, label)] : [..before, new ReaderCard (current!, label), ..after]);
				UpdateResponses ();

				if (hasCards)
					MoveCard (shown[Key (current!)], top);
			} finally {
				movingCards = false;
				pendingShift = 0;
			}
		}

		void UpdateRows (ReaderCard[] rows)
		{
			var keys = rows.Select (row => Key (row.Entry)).ToHashSet ();

			foreach (var (key, card) in shown.ToArray ()) {
				if (keys.Contains (key))
					continue;

				var message = card.Message;

				shown.Remove (key);
				Cards.Children.Remove (card);
				card.ShowSummary ();
				Release (message);
			}

			for (int i = 0; i < rows.Length; i++) {
				var key = Key (rows[i].Entry);

				if (!shown.TryGetValue (key, out var card)) {
					card = CreateCard (rows[i]);
					shown.Add (key, card);
					Cards.Children.Insert (i, card);
				} else {
					card.Update (rows[i].Entry, rows[i].Label);

					if (Cards.Children[i] != card)
						Cards.Children.Move (Cards.Children.IndexOf (card), i);
				}

				ShowState (card, key == Key (current!));
			}
		}

		void ShowState (ConversationCard card, bool isCurrent)
		{
			var previous = card.Message;
			var font = Preferences.User.Typography.Reading;
			var message = isCurrent ? active : opened.GetValueOrDefault (Key (card.Entry));

			if (message != null)
				card.ShowMessage (message, !isCurrent || expanded, conversation != null && message.Body != null, font, Zoom);
			else if (!isCurrent)
				card.ShowSummary ();
			else if (!fullMessageOnScreen)
				card.ShowPreview (preview?.Headers, preview == null ? notice : preview.Preview, font, Zoom);
			else if (previous == null)
				card.ShowLoading ();

			if (card.Message != previous)
				Release (previous);
		}

		void Release (OpenedMessage? message)
		{
			if (message != null && message != active && !opened.ContainsValue (message))
				message.Close ();
		}

		ConversationCard CreateCard (ReaderCard row)
		{
			var card = new ConversationCard (row.Entry, row.Label, () => trusted);

			card.Toggled += OnCardToggled;
			card.ResponseRequested += OnCardResponse;
			card.RecipientSelected += (account, mailbox) => RecipientSelected?.Invoke (account, mailbox);
			card.DetailsRequested += message => _ = ShowMessageDetailsAsync (message);
			card.UnlockRequested += () => _ = UnlockMessageAsync ();
			card.AttachmentSaveRequested += (message, attachment) => _ = SaveAttachmentAsync (attachment, message.AttachmentSource!);
			card.PicturePermissionRequested += ChangePicturePermission;
			card.SizeChanged += OnCardSizeChanged;

			return card;
		}

		void MoveCard (ConversationCard card, double top)
		{
			Scroller.UpdateLayout ();

			if (card.TranslatePoint (default, Cards) is { } place)
				Scroller.Offset = new Vector (0, Math.Clamp (place.Y - top, 0, Scroller.ScrollBarMaximum.Y));
		}

		void OnCardSizeChanged (object? sender, SizeChangedEventArgs e)
		{
			// Pictures that arrive in a message above the visible part must not move the text that the user is reading.
			if (!movingCards && sender is ConversationCard card && card.Bounds.Y + e.PreviousSize.Height <= Scroller.Offset.Y + pendingShift)
				pendingShift += e.NewSize.Height - e.PreviousSize.Height;
		}

		void FollowCards ()
		{
			if (pendingShift == 0 || movingCards)
				return;

			var offset = Scroller.Offset.Y + pendingShift;

			pendingShift = 0;
			Scroller.Offset = new Vector (0, Math.Clamp (offset, 0, Scroller.ScrollBarMaximum.Y));
		}

		void OnCardToggled (ConversationCard card)
		{
			// The keyboard still works in the cards of the previous message.
			if (fullMessageOnScreen && !displayed)
				return;

			var key = Key (card.Entry);
			var message = card.Message;

			if (message == null) {
				clicked = key;
				CardOpened?.Invoke (card.Entry);
				return;
			}

			bool isActive = message == active;

			if (isActive)
				expanded = !expanded;

			if (isActive && expanded)
				opened[key] = message;
			else
				opened.Remove (key);

			ShowState (card, isActive);

			if (isActive) {
				UpdateAuthenticationWarning ();
				VisibleMessageChanged?.Invoke ();
			}
		}

		void OnCardResponse (ConversationCard card, ResponseKind kind)
		{
			if (IsDocumentVisible)
				CardResponse?.Invoke (kind, card.Message == active ? null : card.Entry);
		}

		void EndRender (string stage)
		{
			rendering?.Mark (stage);
			rendering = null;
			var ended = renderEnded;
			renderEnded = null;
			ended?.Invoke ();
		}

		/// <summary>
		/// Stops preparing the next message, and invalidates the current one without removing it from the screen.
		/// </summary>
		void Reset ()
		{
			EndRender ("superseded");
			renderVersion++;
			unlocking?.Cancel ();
			unlocking = null;
			authenticating?.Cancel ();
			authenticating = null;
			ClearAuthenticationWarning ();

			if (Stage.Child is MessageBodyView staged) {
				Stage.Child = null;
				staged.Close ();
			}

			// The previous message must not move when its summary disappears.
			SummaryScroll.MinHeight = fullMessageOnScreen ? SummaryScroll.Bounds.Height : 0;

			active = null;
			displayed = false;
			VisibleMessageChanged?.Invoke ();
			PrintAvailabilityChanged?.Invoke ();
		}

		/// <summary>
		/// Updates only the empty pane, so a search finishing in the background cannot
		/// replace a message opened from the first results.
		/// </summary>
		internal void SetEmptyPrompt (ReaderPrompt prompt)
		{
			SearchingDoodle.IsVisible = prompt == ReaderPrompt.Searching;
			StumpedDoodle.IsVisible = !SearchingDoodle.IsVisible;
			EmptyPrompt.Text = prompt switch {
				ReaderPrompt.Searching => Localization.Shell.SearchingMail,
				ReaderPrompt.NoMatches => Localization.Shell.NoMatches,
				_ => Localization.Reader.SelectAMessageToRead
			};
		}

		/// <summary>
		/// Shows the reading pane's current search or selection prompt.
		/// </summary>
		/// <remarks>
		/// Discards the previous message and its actions before displaying the prompt.
		/// </remarks>
		internal void ShowEmpty ()
		{
			ForgetExpandedCards ();
			SetSearchContext (null);
			SetConversation (null, null, null);
			ShowNotice (string.Empty);
			EmptyState.IsVisible = true;
		}

		/// <summary>
		/// Replaces the current message with a status notice.
		/// </summary>
		/// <remarks>
		/// Clears the message and the original source so actions cannot target the previous message.
		/// In a conversation, the notice appears in the card of the message, and the other cards stay usable.
		/// </remarks>
		/// <param name="text">Status text shown in place of the message.</param>
		internal void ShowNotice (string text)
		{
			Reset ();
			originalSource = null;
			preview = null;
			notice = text;
			fullMessageOnScreen = false;
			SummaryScroll.MinHeight = 0;
			ShowCards ();
			OriginalChanged?.Invoke ();
		}

		/// <summary>
		/// Invalidates actions for the previous selection without flashing a placeholder over a rendered message.
		/// </summary>
		/// <remarks>
		/// With no full message to retain, shows the summary in the same card as the eventual body.
		/// The preview has no original source and does not signal that a message has been read.
		/// </remarks>
		/// <param name="summary">Inbox summary with headers and optional preview text.</param>
		internal void BeginMessageLoad (InboxRow? summary)
		{
			if (!fullMessageOnScreen && summary == null) {
				ShowNotice (Localization.Reader.LoadingMessage);
				return;
			}

			Reset ();
			originalSource = null;
			preview = summary;
			notice = Localization.Reader.LoadingMessage;
			ShowCards ();
			OriginalChanged?.Invoke ();
		}

		/// <summary>
		/// Shows the message headers, attachments, and rendered body.
		/// </summary>
		/// <remarks>
		/// A message that is still being prepared never replaces one that was requested later.
		/// </remarks>
		/// <param name="content">Prepared headers, HTML, pictures, and attachment metadata.</param>
		/// <param name="openSource">Factory that opens the original message for saving or attachment access.</param>
		/// <param name="timing">Timing context for rendering.</param>
		/// <param name="onRenderEnded">Called when this message is displayed, fails, or is superseded.</param>
		internal void ShowMessage (MessageContent content, Func<Task<Stream>> openSource, ActionTiming timing, Action onRenderEnded)
		{
			Display (content, openSource, timing, null, false, onRenderEnded);
		}

		async void Display (MessageContent content, Func<Task<Stream>> openSource, ActionTiming timing, byte[]? attachmentMessage, bool unlocked, Action? onRenderEnded = null)
		{
			var message = new OpenedMessage (content, openSource, unlocked, attachmentMessage);

			Reset ();
			rendering = timing;
			renderEnded = onRenderEnded;
			message.Authentication = CheckAuthenticationAsync (content.Headers);

			if (content.IsLocked) {
				message.Notice = "Unlock this message to read its body and attachments.";
				Present (message, "locked");
				return;
			}

			int version = renderVersion;
			var body = new MessageBodyView (content.Html, content.IsPlainText, PicturesFor (content, unlocked), Preferences.User.Typography, content.Authored);
			string? error = null;

			body.LinkActivated += destination => LinkActivated?.Invoke (destination);
			ApplyAppearance (body);
			timing.Mark ("prepare");
			Stage.Child = body;
			Stage.UpdateLayout ();

			try {
				if (!await body.LoadAsync ())
					error = "This message takes too long to display.";
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				Trace.TraceWarning ("Doodle Mail reader could not display a message ({0}).", ex.GetType ().Name);
				error = "Cannot display this message: " + ex.Message;
			}

			if (version != renderVersion)
				return;

			Stage.Child = null;

			if (error == null) {
				message.Body = body;
			} else {
				body.Close ();
				message.Notice = error;
			}

			Present (message, error == null ? "visible" : "render-failed");
		}

		MessagePictures PicturesFor (MessageContent content, bool unlocked)
		{
			if (conversation == null || current == null)
				return CreatePictures (content, unlocked);

			var key = Key (current);

			if (unlocked || !conversationPictures.TryGetValue (key, out var pictures)) {
				pictures = CreatePictures (content, unlocked);
				conversationPictures[key] = pictures;
			}

			return pictures;
		}

		/// <summary>
		/// Creates the pictures of a message, which come from the cache if they were downloaded earlier.
		/// </summary>
		/// <remarks>
		/// Nothing of a decrypted message may reach the disk, so its pictures do not use the cache.
		/// </remarks>
		/// <param name="content">The prepared message.</param>
		/// <param name="unlocked">Whether the user has decrypted the message.</param>
		/// <returns>The pictures, which are not requested yet.</returns>
		internal MessagePictures CreatePictures (MessageContent content, bool unlocked)
		{
			if (unlocked || ImageCache is not { } cache || content.Authored is not { } html)
				return new MessagePictures (content.Pictures, IsTrusted);

			var key = MessageImageCache.MessageKey (content.Headers.AccountId, content.Headers.MessageId, html);

			return new MessagePictures (content.Pictures, IsTrusted, cache: cache, key: key);
		}

		void Present (OpenedMessage message, string stage)
		{
			if (current == null) {
				message.Close ();
				EndRender ("superseded");
				return;
			}

			active = message;
			originalSource = message.Source;
			displayed = true;
			fullMessageOnScreen = message.Body != null;
			preview = null;
			notice = string.Empty;

			if (message.Body == null)
				opened.Remove (Key (current));
			else if (conversation != null && expanded)
				opened[Key (current)] = message;

			ShowCards (clicked == Key (current) ? null : 0);
			clicked = null;
			OriginalChanged?.Invoke ();
			VisibleMessageChanged?.Invoke ();
			SummaryScroll.MinHeight = 0;
			PrintAvailabilityChanged?.Invoke ();
			EndRender (stage);

			if (IsDocumentVisible)
				DocumentShown?.Invoke ();

			if (active == message)
				message.Body?.StartPictures ();
		}

		bool IsDark ()
		{
			return !SystemTheme.HighContrast && Background is ISolidColorBrush { Color.R: < 128 };
		}

		void ApplyAppearance (MessageBodyView body)
		{
			body.ApplyAppearance (IsDark (), Background is ISolidColorBrush { Color: var surface } ? surface : Colors.Black, Zoom);
		}

		void UpdateReaderAppearance ()
		{
			foreach (var card in shown.Values) {
				if (card.Message?.Body is { } body)
					ApplyAppearance (body);
			}

			if (Stage?.Child is MessageBodyView staged)
				ApplyAppearance (staged);
		}

		/// <summary>
		/// Leaves at least half of the reading pane to the messages, however long the summary is.
		/// </summary>
		/// <param name="availableSize">Size offered by the window, which may be unbounded.</param>
		/// <returns>The desired size of the reader.</returns>
		protected override Size MeasureOverride (Size availableSize)
		{
			SummaryScroll.MaxHeight = availableSize.Height / 2;

			return base.MeasureOverride (availableSize);
		}

		/// <summary>
		/// Updates the message bodies when the background of the reader changes.
		/// </summary>
		/// <remarks>
		/// The messages are only styled again, so selections and folded cards survive a theme change.
		/// </remarks>
		/// <param name="change">The Avalonia property change.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == BackgroundProperty)
				UpdateReaderAppearance ();
		}

		void UpdateAuthenticationWarning ()
		{
			// While this message is being prepared, the screen can still show the previous one.
			bool loading = fullMessageOnScreen && !displayed;

			AuthenticationWarning.IsVisible = warningKey != null && !loading && (conversation == null || expanded);
		}

		void ClearAuthenticationWarning ()
		{
			warningKey = null;
			AuthenticationWarningText.Text = null;
			AuthenticationWarning.IsVisible = false;
		}

		void OnDismissAuthentication (object? sender, RoutedEventArgs e)
		{
			if (warningKey is { } key)
				dismissedWarnings.Add (key);

			ClearAuthenticationWarning ();
		}

		/// <summary>
		/// Checks the displayed message off the UI thread and publishes a warning only while it remains selected.
		/// </summary>
		/// <remarks>
		/// Opens only the cached original, without interrupting IMAP monitoring or prefetching.
		/// Dismissals last for this reader and use storage identities, not Message-Id.
		/// </remarks>
		/// <param name="headers">Headers and storage identity of the active message.</param>
		/// <param name="dns">Resolver for the authentication checks, or null to use the system DNS servers.</param>
		/// <returns>Findings for this card's details dialog, or null if interrupted or unavailable.</returns>
		internal async Task<MessageAuthentication?> CheckAuthenticationAsync (MessageHeaders headers, IDnsResolver? dns = null)
		{
			if (!headers.HasAuthenticationHeaders)
				return MessageAuthentication.Unsigned;

			if (headers.AuthenticationSource is not { } source)
				return null;

			using var stop = new CancellationTokenSource ();
			var token = stop.Token;

			authenticating = stop;
			stop.CancelAfter (TimeSpan.FromSeconds (30));

			try {
				var result = await Task.Run (async () => {
					using var stream = source.Open ();

					return await MessageAuthentication.VerifyAsync (stream, source.Provider, dns ?? authenticationDns.Value, token);
				}, token);

				token.ThrowIfCancellationRequested ();

				if (result.Warn && headers.MessageKey is { } message && !dismissedWarnings.Contains ((headers.AccountId, message))) {
					warningKey = (headers.AccountId, message);
					AuthenticationWarningText.Text = string.Format (Localization.Reader.CouldNotVerifySender, result.Author);
					UpdateAuthenticationWarning ();
				}

				return result;
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				return null;
			} catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or
				FormatException or NotSupportedException or InvalidOperationException or ArgumentException or KeyNotFoundException) {
				Trace.TraceWarning ("Message authentication unavailable ({0}).", ex.GetType ().Name);
				return null;
			} finally {
				if (authenticating == stop)
					authenticating = null;
			}
		}

		void OnMessageDetails (object? sender, RoutedEventArgs e)
		{
			if (active is { } message)
				_ = ShowMessageDetailsAsync (message);
		}

		Task ShowMessageDetailsAsync (OpenedMessage message)
		{
			var owner = (Window) TopLevel.GetTopLevel (this)!;
			var dialog = new MessageDetailsWindow (message.Content.Signatures, message.Encryption, message.Content.IsLocked, message.Authentication);

			return dialog.ShowDialog (owner);
		}

		async Task SaveAttachmentAsync (ReaderAttachment attachment, Func<Task<Stream>> source)
		{
			using var timing = ActionTiming.Begin ("attachment.save");
			var owner = TopLevel.GetTopLevel (this) as Window;

			try {
				var file = await TopLevel.GetTopLevel (this)!.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
					Title = Localization.Reader.SaveAttachmentAs,
					SuggestedFileName = attachment.Name,
					ShowOverwritePrompt = true,
					FileTypeChoices = [new FilePickerFileType ("All files") { Patterns = ["*"] }],
				});

				if (file == null)
					return;

				string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
				using var stream = await source ();

				await Task.Run (() => attachment.Save (stream, destination));
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or
				InvalidOperationException or NotSupportedException or SqliteException) {
				await MessageBox.ShowAsync (owner, ex.Message, Localization.Reader.CannotSaveAttachment, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		bool IsTrusted (string host)
		{
			return ImageDomains.IsTrusted (trusted, host);
		}

		/// <summary>
		/// Applies saved host and wildcard permissions to reader menus and future requests, including redirects.
		/// Images already displayed and explicit one-message downloads are unaffected.
		/// </summary>
		/// <param name="hosts">Complete set of permitted ASCII hosts and patterns, matched without regard to case.</param>
		internal void SetTrustedImageHosts (string[] hosts)
		{
			trusted = hosts.ToFrozenSet (StringComparer.OrdinalIgnoreCase);

			foreach (var card in shown.Values)
				card.Notices?.UpdatePictures ();
		}

		void ChangePicturePermission (OpenedMessage message, string host)
		{
			if (message.Body is not { } body || !body.Pictures.PermissionOptions (trusted).Contains (host, StringComparer.Ordinal))
				return;

			bool allow = !trusted.Contains (host);

			try {
				var hosts = Preferences.User.ChangeTrustedImageHosts (allow ? [host] : [], allow ? [] : [host]);

				SetTrustedImageHosts (hosts);

				if (allow)
					body.RetryPictures ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				body.Pictures.ReportProblem ("Cannot save image permission: " + ex.Message);
			}
		}

		/// <summary>
		/// Reads the selected text from the displayed message.
		/// </summary>
		/// <param name="card">Expanded conversation member to query, or null for the active message.</param>
		/// <returns>A task yielding the selected text, an empty string for no selection, or null if the message is not visible.</returns>
		internal Task<string?> SelectedTextAsync (IFolderEntry? card = null)
		{
			var message = card == null ? active : opened.GetValueOrDefault (Key (card));

			return Task.FromResult (CanPrint ? message?.Body?.Viewer.SelectedText : null);
		}

		/// <summary>
		/// Gets the rendered body of a message, from which a response takes the selection and the downloaded pictures.
		/// </summary>
		/// <param name="card">The entry of an open card, or null for the active message.</param>
		/// <returns>The view of the message, or null if it has no body or is not ready.</returns>
		internal MessageBodyView? FindBody (IFolderEntry? card = null)
		{
			return CanPrint ? (card == null ? active : opened.GetValueOrDefault (Key (card)))?.Body : null;
		}

		/// <summary>
		/// Describes the displayed message for the print window.
		/// </summary>
		/// <returns>The message with the pictures that are visible in the reader, or null if it is not ready to print.</returns>
		internal PrintJob? CreatePrintJob ()
		{
			if (!CanPrint || active is not { Body.Viewer: { } viewer, Content: { } content })
				return null;

			return new PrintJob (content.Headers.Subject, PrintJob.CreateHeader (content.Headers.Subject, PrintJob.HeaderLines (content)), viewer.HasSelection, viewer.Paginate);
		}

		/// <summary>
		/// Opens the print window for the displayed message.
		/// </summary>
		/// <returns>A task that completes when the window closes. It does not tell whether the user has printed the message.</returns>
		/// <exception cref="InvalidOperationException">
		/// The current message is not ready to print.
		/// </exception>
		internal async Task PrintAsync ()
		{
			var job = CreatePrintJob () ?? throw new InvalidOperationException ("The message is not ready to print.");

			await new PrintWindow (Localization.Printing.PrintMessage, job).ShowDialog ((Window) TopLevel.GetTopLevel (this)!);
		}

		/// <summary>
		/// Prompts for a destination and writes the original message as an EML file.
		/// </summary>
		/// <remarks>
		/// Canceling leaves the destination untouched. The copy is completed in a sibling file before replacing the destination.
		/// </remarks>
		/// <param name="owner">Window that owns the save dialog.</param>
		/// <returns>A task that completes after cancellation or after the original has been saved.</returns>
		/// <exception cref="InvalidOperationException">
		/// No original message source is available.
		/// </exception>
		/// <exception cref="IOException">
		/// The message could not be copied or the destination file could not be replaced.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the original message, destination file or destination directory was denied.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The chosen location is not a local file.
		/// </exception>
		internal async Task SaveMessageAsync (Window owner)
		{
			var source = originalSource ?? throw new InvalidOperationException ("The message is not ready to save.");
			var file = await owner.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
				Title = Localization.Reader.SaveMessageAs,
				SuggestedFileName = ReaderAttachment.MessageFileName (active?.Content.Headers.Subject ?? string.Empty),
				DefaultExtension = "eml",
				ShowOverwritePrompt = true,
				FileTypeChoices = [new FilePickerFileType ("Email messages") { Patterns = ["*.eml"], MimeTypes = ["message/rfc822"] }],
			});

			if (file == null)
				return;

			string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
			using var input = await source ();
			string temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());
			using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

			try {
				await input.CopyToAsync (output);
				output.Close ();
				File.Move (temp, destination, true);
			} finally {
				output.Close ();
				File.Delete (temp);
			}
		}

		async Task UnlockMessageAsync ()
		{
			if (active is not { Content.IsLocked: true } locked || current == null || unlocking != null || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			using var stop = new CancellationTokenSource ();
			var token = stop.Token;
			var button = shown.GetValueOrDefault (Key (current))?.Notices?.UnlockButton;
			char[]? passphrase = null;

			unlocking = stop;

			if (button != null)
				button.IsEnabled = false;

			try {
				using var stream = await locked.Source ();
				using var message = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source, token), token);
				var keys = IncomingAutocrypt.Keys;
				var key = await Task.Run (() => OfflineOpenPgpContext.FindRecipient (message, keys, token), token);

				token.ThrowIfCancellationRequested ();

				var prompt = new UnlockSigningKeyWindow (key.Mailbox ?? key.UserId, key.Fingerprint, decrypt: true);

				passphrase = await prompt.ShowDialog<char[]?> (owner);

				if (passphrase == null)
					return;

				var result = await Task.Run (() => {
					var ring = keys.ReadPersonalKeyRing (key.Fingerprint, OpenPgpProfile.UnprotectSecret);
					using var context = message.Body is MultipartEncrypted
						? new OfflineOpenPgpContext (personal: ring, password: _ => new string (passphrase))
						: OfflineOpenPgpContext.ForReading (message, keys, token, ring, _ => new string (passphrase));

					return MessageContent.Unlock (message, context, keys, token);
				}, token);

				token.ThrowIfCancellationRequested ();

				Display (result.Content with { Headers = locked.Content.Headers }, locked.Source, ActionTiming.Start ("message.unlock"), result.AttachmentMessage, true);
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex) || ex is PrivateKeyNotFoundException) {
				if (!token.IsCancellationRequested) {
					var error = ex is UnauthorizedAccessException ? "Could not unlock the personal key. Check its passphrase." : "Cannot unlock message: " + ex.Message;

					await MessageBox.ShowAsync (owner, error, Localization.Reader.CannotUnlockMessage, MessageBoxButton.OK, MessageBoxImage.Error);
				}
			} finally {
				if (passphrase != null)
					Array.Clear (passphrase);

				if (unlocking == stop) {
					unlocking = null;

					if (button != null)
						button.IsEnabled = true;
				}
			}
		}
	}
}
