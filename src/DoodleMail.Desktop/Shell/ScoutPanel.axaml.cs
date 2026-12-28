// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Hosts a text-only chat optionally scoped to the selected email or conversation.
	/// </summary>
	internal partial class ScoutPanel : UserControl
	{
		readonly List<(string Prompt, string Reply)> history = [];
		readonly HttpClient? transport;
		ScoutConnection? connection;
		CancellationTokenSource? request;
		MessageContent? chatMessage;
		IFolderEntry[]? chatConversation;
		ScoutMail? mail;

		/// <summary>
		/// Gets or sets the lookup for the fully displayed, selected message, without loading mail.
		/// </summary>
		/// <value>A callback returning the same prepared instance while it remains current, or null without a reader.</value>
		internal Func<MessageContent?>? CurrentMessage { get; set; }

		/// <summary>
		/// Gets or sets the lookup for the selected thread, including collapsed messages.
		/// </summary>
		/// <value>The same membership array while the thread is current, or null without a selected thread.</value>
		internal Func<IFolderEntry[]?>? CurrentConversation { get; set; }

		/// <summary>
		/// Gets or sets the cache-only reader invoked on the first question about a thread.
		/// </summary>
		/// <value>A callback returning the available excerpts, or null when none can be read.</value>
		internal Func<IFolderEntry[], CancellationToken, Task<ScoutMail?>>? ReadConversationAsync { get; set; }

		/// <summary>
		/// Creates a closed panel without opening a mailbox or loading a model.
		/// </summary>
		public ScoutPanel () : this (null)
		{
		}

		/// <summary>
		/// Creates a panel with an optional caller-owned transport for testing chat requests.
		/// </summary>
		internal ScoutPanel (HttpClient? transport)
		{
			this.transport = transport;

			InitializeComponent ();

			GeneralChat.IsCheckedChanged += OnContextChanged;
			ThisEmail.IsCheckedChanged += OnContextChanged;
			ThisConversation.IsCheckedChanged += OnContextChanged;
			Prompt.AddHandler (KeyDownEvent, OnPromptKey, RoutingStrategies.Tunnel);
			Prompt.PropertyChanged += (_, e) => {
				if (e.Property == TextBox.TextProperty)
					Send.IsEnabled = Prompt.IsEnabled && !string.IsNullOrWhiteSpace (Prompt.Text);
			};
			Unloaded += (_, _) => CloseChat ();
		}

		/// <summary>
		/// Enables chat for a valid local selection, or invites the user to set up Scout.
		/// </summary>
		/// <remarks>
		/// Changing the server or model clears the draft and history before either can reach another provider.
		/// Opening settings without changing the selection leaves the conversation intact.
		/// </remarks>
		internal void ShowConnection (ScoutConnection? selection)
		{
			if (selection != null && (OpenAIChatClient.LocalAddress (selection.Endpoint) == null || string.IsNullOrWhiteSpace (selection.Model)))
				selection = null;

			if (connection == selection)
				return;

			connection = selection;
			Chat.IsVisible = selection != null;
			Setup.IsVisible = selection == null;
			ClearChat ();

			if (IsEffectivelyVisible)
				FocusPanel ();
		}

		void FocusPanel ()
		{
			Dispatcher.UIThread.Post (() => {
				if (!IsEffectivelyVisible)
					return;

				if (Chat.IsVisible)
					Prompt.Focus ();
				else
					Dismiss.Focus ();
			}, DispatcherPriority.Loaded);
		}

		void CloseChat ()
		{
			if (chatMessage != null || chatConversation != null)
				ClearChat ();
			else
				request?.Cancel ();
		}

		void ClearChat (MessageContent? email = null, IFolderEntry[]? thread = null, bool keepDraft = false)
		{
			var previous = request;

			request = null;
			previous?.Cancel ();
			chatMessage = email;
			chatConversation = thread;
			mail = email == null ? null : ScoutMail.FromMessage (email);
			history.Clear ();
			Transcript.Children.Clear ();

			if (!keepDraft) {
				Prompt.IsUndoEnabled = false;
				Prompt.Clear ();
				Prompt.IsUndoEnabled = true;
			}

			if (email == null && thread == null)
				GeneralChat.IsChecked = true;

			Status.Text = email != null && mail == null ? Localization.Shell.ScoutNoText : null;
			UpdateChat ();
		}

		void OnContextChanged (object? sender, RoutedEventArgs e)
		{
			if (sender is not RadioButton { IsChecked: true } selected)
				return;

			bool keepDraft = chatMessage == null && chatConversation == null && history.Count == 0 && request == null;

			if (selected == GeneralChat) {
				if (chatMessage == null && chatConversation == null)
					return;

				ClearChat ();
			} else if (selected == ThisEmail && ShareableMessage () is { } email) {
				ClearChat (email: email, keepDraft: keepDraft);
			} else if (selected == ThisConversation && SelectedConversation () is { } thread) {
				ClearChat (thread: thread, keepDraft: keepDraft);
			} else {
				ClearChat ();
				Status.Text = Localization.Shell.ScoutMessageChanged;
			}
		}

		void UpdateChat ()
		{
			Welcome.IsVisible = Transcript.Children.Count == 0;
			Conversation.IsVisible = !Welcome.IsVisible;
			NewChat.IsVisible = Conversation.IsVisible || chatMessage != null || chatConversation != null;
			Description.Text = connection == null ? Localization.Shell.ScoutWelcome :
				chatConversation != null ? Localization.Shell.ScoutConversationWelcome :
				chatMessage != null ? Localization.Shell.ScoutMessageWelcome : Localization.Shell.ScoutChatWelcome;


			if (chatConversation != null) {
				ChatNotice.Text = mail is { Partial: true } ? string.Format (Localization.Shell.ScoutConversationPartial, mail.Messages.Length, chatConversation.Length) :
					Localization.Shell.ScoutConversationNotice;
			} else {
				ChatNotice.Text = mail == null ? Localization.Shell.ScoutChatNotice :
					mail.Partial ? Localization.Shell.ScoutTruncated : Localization.Shell.ScoutMessageNotice;
			}

			UpdateContexts ();
			Prompt.IsReadOnly = Cancel.IsVisible = request != null;
			Prompt.IsEnabled = chatMessage == null || mail != null;
			Send.IsEnabled = Prompt.IsEnabled && !string.IsNullOrWhiteSpace (Prompt.Text);
			Send.IsVisible = request == null;
		}

		MessageContent? ShareableMessage ()
		{
			return CurrentMessage?.Invoke () is { IsLocked: false, BodyMarkup.IsEmpty: false } current ? current : null;
		}

		IFolderEntry[]? SelectedConversation ()
		{
			return ReadConversationAsync != null && CurrentConversation?.Invoke () is { Length: > 1 } members ? members : null;
		}

		void UpdateContexts ()
		{
			ThisEmail.IsEnabled = connection != null && ShareableMessage () != null;
			ThisConversation.IsEnabled = connection != null && SelectedConversation () != null;
		}

		bool CheckContext ()
		{
			if ((chatMessage == null || ReferenceEquals (chatMessage, ShareableMessage ())) &&
				(chatConversation == null || ReferenceEquals (chatConversation, SelectedConversation ())))
				return true;

			ClearChat ();
			Status.Text = Localization.Shell.ScoutMessageChanged;
			return false;
		}

		/// <summary>
		/// Drops excerpts, draft and replies when the selected email or thread changes.
		/// </summary>
		/// <remarks>
		/// General chats survive reader changes. Canceling a request cannot recall text already sent.
		/// </remarks>
		internal void RefreshMessage ()
		{
			if (connection != null && CheckContext ())
				UpdateContexts ();
		}

		void OnNewChat (object? sender, RoutedEventArgs e)
		{
			ClearChat ();
			Prompt.Focus ();
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			request?.Cancel ();
			Prompt.Focus ();
		}

		async void OnPromptKey (object? sender, KeyEventArgs e)
		{
			if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) {
				e.Handled = true;
				await SendAsync ();
			}
		}

		async void OnSend (object? sender, RoutedEventArgs e)
		{
			await SendAsync ();
		}

		void AddMessage (string speaker, string text)
		{
			var label = new TextBlock { Text = speaker, FontWeight = FontWeight.SemiBold };
			var message = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
			var item = new StackPanel { Spacing = 4, Children = { label, message } };

			AutomationProperties.SetLiveSetting (message, AutomationLiveSetting.Polite);
			Transcript.Children.Add (item);
			Dispatcher.UIThread.Post (() => {
				// Show short replies in full, but start long replies at the first line.
				if (item.Parent == Transcript && Conversation.IsEffectivelyVisible)
					item.BringIntoView (new Rect (0, 0, item.Bounds.Width, Math.Min (item.Bounds.Height, Conversation.Viewport.Height)));
			}, DispatcherPriority.Loaded);
		}

		async Task SendAsync ()
		{
			var prompt = Prompt.Text;

			if (request != null || connection == null || !Prompt.IsEnabled || string.IsNullOrWhiteSpace (prompt) || !CheckContext ())
				return;

			var selection = connection;
			var thread = chatConversation;
			var client = new OpenAIChatClient (selection.Endpoint, transport);
			using var stop = new CancellationTokenSource ();
			string? reply = null, error = null;

			request = stop;
			AddMessage (Localization.Shell.ScoutYou, prompt);
			Prompt.Clear ();
			Status.Text = Localization.Shell.ScoutThinking;
			UpdateChat ();
			Prompt.Focus ();

			try {
				if (thread != null && mail == null && ReadConversationAsync != null) {
					var context = await ReadConversationAsync (thread, stop.Token);

					if (request != stop || !CheckContext ())
						return;

					stop.Token.ThrowIfCancellationRequested ();

					mail = context;
					UpdateChat ();
				}

				if (thread != null && mail == null)
					error = Localization.Shell.ScoutNoThreadText;
				else
					reply = await client.CompleteAsync (selection.Model, history, prompt, mail, stop.Token);
			} catch (OperationCanceledException) {
				error = Localization.Settings.ScoutTimeout;
			} catch (HttpRequestException ex) {
				error = OpenAIChatClient.RequestError (ex);
			} catch (JsonException) {
				error = Localization.Settings.ScoutInvalidResponse;
			} catch (Exception ex) when (thread != null && MainWindow.IsConnectionError (ex)) {
				error = Localization.Shell.ScoutConversationError;
			}

			if (request != stop || !CheckContext ())
				return;

			request = null;
			Status.Text = stop.IsCancellationRequested ? null : error;

			if (reply != null && !stop.IsCancellationRequested) {
				history.Add ((prompt, reply));
				AddMessage (Localization.Settings.Scout, reply);
			} else {
				Transcript.Children.RemoveAt (Transcript.Children.Count - 1);
				Prompt.Text = prompt;
				Prompt.CaretIndex = prompt.Length;
			}

			UpdateChat ();
		}

		/// <summary>
		/// Connects the panel to its toolbar toggle for the lifetime of the mail window.
		/// Closing the panel returns keyboard focus to the toggle.
		/// </summary>
		internal void Attach (ToggleButton launcher)
		{
			launcher.IsCheckedChanged += (_, _) => {
				IsVisible = launcher.IsChecked == true;

				if (IsVisible) {
					RefreshMessage ();
					FocusPanel ();
				} else {
					CloseChat ();
					launcher.Focus ();
				}
			};

			Dismiss.Click += (_, _) => launcher.IsChecked = false;
			KeyDown += (_, e) => {
				if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) {
					launcher.IsChecked = false;
					e.Handled = true;
				}
			};
		}
	}
}
