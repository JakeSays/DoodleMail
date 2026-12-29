// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoodleMail.Storage;
using MimeKit;
using Path = Avalonia.Controls.Shapes.Path;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays one message of the reader: a summary while it is folded, otherwise its header, notices, attachments and body.
	/// </summary>
	/// <remarks>
	/// Only the body contains content of the sender. It cannot draw outside of its own area, so nothing in a message
	/// can look like one of the controls above it.
	/// </remarks>
	internal sealed partial class ConversationCard : UserControl
	{
		const double CompactWidth = 600;
		const double CompactResponsesWidth = 110;
		const double BodyMargin = 8;

		static readonly SenderBadge badge = new SenderBadge ();
		static readonly Geometry detailsIcon = Geometry.Parse ("M10,2 A8,8 0 1 0 10,18 A8,8 0 1 0 10,2 Z M10,9 V14 M10,6 V7");

		readonly Func<string, bool> isTrusted;

		/// <summary>
		/// Creates a folded card.
		/// </summary>
		/// <param name="entry">The message to summarize.</param>
		/// <param name="label">Search match or context label with the source folder, or null for an ordinary card.</param>
		/// <param name="isTrusted">Checks whether pictures from an ASCII host name may load automatically.</param>
		internal ConversationCard (IFolderEntry entry, string? label, Func<string, bool> isTrusted)
		{
			InitializeComponent ();

			this.isTrusted = isTrusted;
			Entry = entry;
			Update (entry, label);
			ShowSummary ();
		}

		/// <summary>
		/// Raised when the user clicks the header to open, fold or unfold the message.
		/// </summary>
		internal event Action<ConversationCard>? Toggled;

		/// <summary>
		/// Raised when the user replies to the open message or forwards it.
		/// </summary>
		internal event Action<ConversationCard, ResponseKind>? ResponseRequested;

		/// <summary>
		/// Raised when the user selects a mailbox in the header, with the account of the message.
		/// </summary>
		internal event Action<Guid?, MailboxAddress>? RecipientSelected;

		/// <summary>
		/// Raised when the user opens the signature and encryption details.
		/// </summary>
		internal event Action<OpenedMessage>? DetailsRequested;

		/// <summary>
		/// Raised when the user wants to decrypt the locked message.
		/// </summary>
		internal event Action? UnlockRequested;

		/// <summary>
		/// Raised when the user saves an attachment.
		/// </summary>
		internal event Action<OpenedMessage, ReaderAttachment>? AttachmentSaveRequested;

		/// <summary>
		/// Raised when the user changes the permission of a host for the pictures of all messages.
		/// </summary>
		internal event Action<OpenedMessage, string>? PicturePermissionRequested;

		/// <summary>
		/// Gets the summarized message.
		/// </summary>
		/// <value>The folder entry from the latest update.</value>
		internal IFolderEntry Entry { get; private set; }

		/// <summary>
		/// Gets the opened message.
		/// </summary>
		/// <value>The message, also while the active card is folded, or null if only a summary is available.</value>
		internal OpenedMessage? Message { get; private set; }

		/// <summary>
		/// Gets whether the header reacts to clicks.
		/// </summary>
		/// <value>False while the message loads, and for a message outside of a conversation.</value>
		internal bool CanToggle { get; private set; }

		/// <summary>
		/// Gets the row with the authors of the open message and the button for its details.
		/// </summary>
		/// <value>The row, or null if there is only a summary.</value>
		internal WrapPanel? Senders { get; private set; }

		/// <summary>
		/// Gets the rows with the recipients of the open message.
		/// </summary>
		/// <value>The rows, or null if there is only a summary.</value>
		internal StackPanel? Recipients { get; private set; }

		/// <summary>
		/// Gets the buttons for replying and forwarding.
		/// </summary>
		/// <value>The buttons, or null while no message is open.</value>
		internal ResponseBar? Responses { get; private set; }

		/// <summary>
		/// Gets the notices, attachments and picture banner.
		/// </summary>
		/// <value>The controls, or null while no message is open.</value>
		internal MessageNotices? Notices { get; private set; }

		/// <summary>
		/// Gets the area for the content of the sender.
		/// </summary>
		/// <value>The area with the message, its preview or a notice, or null if there is only a summary.</value>
		internal Border? Body { get; private set; }

		/// <summary>
		/// Refreshes the summary, for example after a change in the folder. An open message stays open.
		/// </summary>
		/// <param name="entry">The current row of the message.</param>
		/// <param name="label">Search match or context label with the source folder, or null for an ordinary card.</param>
		internal void Update (IFolderEntry entry, string? label)
		{
			var culture = CultureInfo.CurrentCulture;

			if (ReferenceEquals (Avatar.Content, entry) && SearchLabel.Text == label)
				return;

			Entry = entry;
			Avatar.Content = entry;
			Sender.Text = (string) badge.Convert (entry, typeof (string), null, culture)!;
			Received.Text = ((IMessageListItem) entry).Received?.ToString ("g", culture) ?? string.Empty;
			SearchLabel.Text = label;
			SearchLabel.IsVisible = !string.IsNullOrEmpty (label);
			ToolTip.SetTip (SearchLabel, label);
			AutomationProperties.SetName (Face, $"{Sender.Text}, {Received.Text}");
		}

		/// <summary>
		/// Shows only the summary. The caller releases a message that was open.
		/// </summary>
		internal void ShowSummary ()
		{
			RemoveOpenParts ();
			ShowState (false, true, ((IMessageListItem) Entry).Preview);
		}

		/// <summary>
		/// Shows that the message of a folded card is being opened.
		/// </summary>
		internal void ShowLoading ()
		{
			RemoveOpenParts ();
			ShowState (false, false, Localization.Reader.LoadingMessage);
		}

		/// <summary>
		/// Shows the header with a text in place of the body, before the message is available or if it cannot be read.
		/// </summary>
		/// <param name="headers">The headers from the envelope, or null to show the sender only.</param>
		/// <param name="text">The start of the message or a status, or an empty text while loading.</param>
		/// <param name="font">The reading font.</param>
		/// <param name="zoom">The magnification of the text, with 1 for the default size.</param>
		internal void ShowPreview (MessageHeaders? headers, string? text, MailFont font, double zoom)
		{
			RemoveOpenParts ();
			AddHeader (headers?.Addresses ?? new HeaderAddresses ([], [], []), headers?.AccountId, null);
			AddBody (CreateText (string.IsNullOrWhiteSpace (text) ? Localization.Reader.LoadingMessage : text, font, zoom));
			ShowState (true, false, null);
		}

		/// <summary>
		/// Shows an opened message.
		/// </summary>
		/// <param name="message">The message whose body is already rendered, locked or not available.</param>
		/// <param name="expanded">False to keep the message in memory and only show its summary.</param>
		/// <param name="foldable">Whether the user can fold the message.</param>
		/// <param name="font">The reading font for a text in place of the body.</param>
		/// <param name="zoom">The magnification of that text, with 1 for the default size.</param>
		internal void ShowMessage (OpenedMessage message, bool expanded, bool foldable, MailFont font, double zoom)
		{
			if (Message != message) {
				RemoveOpenParts ();
				Message = message;
				AddHeader (message.Content.Headers.Addresses, message.Content.Headers.AccountId, message);
				AddResponses ();
				AddNotices (message);
				AddBody (message.Body);
			}

			if (message.Body == null)
				Body!.Child = CreateText (message.Notice, font, zoom);

			ShowState (expanded, foldable, ((IMessageListItem) Entry).Preview);
		}

		/// <summary>
		/// Allows replies only while the original message is available.
		/// </summary>
		/// <param name="enabled">True to enable the buttons in the header.</param>
		internal void SetResponsesEnabled (bool enabled)
		{
			if (Responses != null)
				Responses.IsEnabled = enabled;
		}

		/// <summary>
		/// Limits the response buttons to their icons in a narrow reading pane.
		/// </summary>
		/// <param name="e">The previous and the current size.</param>
		protected override void OnSizeChanged (SizeChangedEventArgs e)
		{
			base.OnSizeChanged (e);
			UpdateResponsesWidth ();
		}

		void UpdateResponsesWidth ()
		{
			if (Responses != null)
				Responses.MaxWidth = Bounds.Width is > 0 and < CompactWidth ? CompactResponsesWidth : double.PositiveInfinity;
		}

		void RemoveOpenParts ()
		{
			// The body can move to another card, so it must not keep its parent.
			if (Body != null)
				Body.Child = null;

			Notices?.Close ();

			foreach (var part in new Control?[] { Senders, Recipients, Responses }) {
				if (part != null)
					Header.Children.Remove (part);
			}

			while (Sections.Children.Count > 1)
				Sections.Children.RemoveAt (1);

			Message = null;
			Senders = null;
			Recipients = null;
			Responses = null;
			Notices = null;
			Body = null;
		}

		/// <summary>
		/// Shows or hides the parts of an open message.
		/// </summary>
		/// <param name="open">Whether the card shows more than the summary.</param>
		/// <param name="foldable">Whether the header reacts to clicks.</param>
		/// <param name="snippet">The text below the sender in the summary.</param>
		void ShowState (bool open, bool foldable, string? snippet)
		{
			CanToggle = foldable;
			Snippet.Text = snippet;
			Sender.IsVisible = Snippet.IsVisible = !open;

			foreach (var part in new Control?[] { Senders, Recipients, Responses, Body }) {
				if (part != null)
					part.IsVisible = open;
			}

			if (Notices != null)
				Notices.IsExpanded = open;

			Face.Focusable = foldable;
			Face.Classes.Set ("foldable", foldable);
			Face.Classes.Set ("folded", foldable && !open);
			Face.Classes.Set ("open", open);
			AutomationProperties.SetHelpText (Face, open ? "Expanded" : "Collapsed");
			AutomationProperties.SetItemStatus (Face, Message == null && !foldable ? "Loading" : null);
		}

		void AddHeader (HeaderAddresses addresses, Guid? accountId, OpenedMessage? message)
		{
			Senders = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
			Recipients = new StackPanel ();

			if (addresses.From.Count > 0)
				AddMailboxes (Senders, addresses.From, accountId, FontWeight.SemiBold);
			else
				Senders.Children.Add (new TextBlock { Text = Sender.Text, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });

			if (message != null)
				Senders.Children.Add (CreateDetailsButton (message));

			foreach (var (label, list) in new[] { ("To", addresses.To), ("Cc", addresses.Cc) }) {
				if (list.Count == 0)
					continue;

				var row = new WrapPanel ();

				row.Children.Add (new TextBlock { Text = label + ":", Margin = new Thickness (0, 0, 4, 0) });
				AddMailboxes (row, list, accountId, FontWeight.Normal);
				Recipients.Children.Add (row);
			}

			Grid.SetColumn (Senders, 1);
			Grid.SetColumn (Recipients, 1);
			Grid.SetRow (Recipients, 1);
			Header.Children.Add (Senders);
			Header.Children.Add (Recipients);
		}

		void AddMailboxes (WrapPanel row, InternetAddressList list, Guid? accountId, FontWeight weight)
		{
			foreach (var (text, mailbox) in HeaderAddresses.Parts (list)) {
				// Trailing spaces do not take part in the measurement of a text block.
				var label = new TextBlock {
					Text = text.TrimEnd (), FontWeight = weight, TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness (0, 0, text.EndsWith (' ') ? 4 : 0, 0)
				};

				if (mailbox == null) {
					row.Children.Add (label);
					continue;
				}

				var button = new Button { Content = label, Classes = { "recipient" } };

				ToolTip.SetTip (button, mailbox.Address);
				AutomationProperties.SetName (button, text);
				AutomationProperties.SetHelpText (button, mailbox.Address);
				button.Click += (_, e) => {
					e.Handled = true;
					RecipientSelected?.Invoke (accountId, mailbox);
				};
				row.Children.Add (button);
			}
		}

		Button CreateDetailsButton (OpenedMessage message)
		{
			var button = new Button {
				Theme = (ControlTheme?) App.Current.Resource ("EditorToolbarButton"), MinHeight = 0, Width = 22, Height = 22,
				Padding = new Thickness (3), Margin = new Thickness (4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
			};
			var icon = new Path { Width = 16, Height = 16, Stretch = Stretch.Uniform, StrokeThickness = 1.5, Data = detailsIcon };

			icon.Bind (Path.StrokeProperty, button.GetObservable (ForegroundProperty));
			button.Content = icon;
			ToolTip.SetTip (button, Localization.Reader.MessageDetails);
			AutomationProperties.SetName (button, Localization.Reader.MessageDetails);
			button.Click += (_, e) => {
				e.Handled = true;
				DetailsRequested?.Invoke (message);
			};

			return button;
		}

		void AddResponses ()
		{
			Responses = new ResponseBar ();
			Responses.ResponseRequested += kind => ResponseRequested?.Invoke (this, kind);
			Grid.SetColumn (Responses, 2);
			Header.Children.Add (Responses);
			UpdateResponsesWidth ();
		}

		void AddNotices (OpenedMessage message)
		{
			Notices = new MessageNotices (message, isTrusted);
			Notices.UnlockRequested += () => UnlockRequested?.Invoke ();
			Notices.AttachmentSaveRequested += attachment => AttachmentSaveRequested?.Invoke (message, attachment);
			Notices.PicturePermissionRequested += host => PicturePermissionRequested?.Invoke (message, host);
			Sections.Children.Add (Notices);
		}

		void AddBody (Control? content)
		{
			Body = new Border { Child = content, Classes = { "card-body" } };
			Sections.Children.Add (Body);
		}

		static TextBlock CreateText (string text, MailFont font, double zoom)
		{
			const double PixelsPerPoint = 96.0 / 72;

			return new TextBlock {
				Text = text, Margin = new Thickness (BodyMargin), TextWrapping = TextWrapping.Wrap,
				FontFamily = new FontFamily (font.Family), FontSize = font.Points * PixelsPerPoint * zoom
			};
		}

		void OnFace (object? sender, RoutedEventArgs e)
		{
			if (CanToggle && e.Source == Face)
				Toggled?.Invoke (this);
		}
	}
}
