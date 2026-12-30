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
	/// Hosts a text-only chat optionally scoped to selected or locally searched mail.
	/// </summary>
	internal partial class ScoutPanel : UserControl
	{
		readonly List<(string Prompt, string Reply)> history = [];
		readonly HttpClient? transport;
		ScoutConnection? connection;
		event Action? ConnectionChanged;
		CancellationTokenSource? request;
		ScoutSummaryBar? summary;
		MessageContent? summaryMessage;
		IFolderEntry[]? summaryConversation;
		ScoutMail? summaryContext;
		CancellationTokenSource? summarizing;
		MessageContent? chatMessage;
		IFolderEntry[]? chatConversation;
		ScoutSource[]? sources;
		Progress<ScoutSearchProgress>? searchProgress;
		Location? searchFolder;
		Location? sourceRoot;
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
		/// Gets or sets the cache-only reader invoked for a summary or the first question about a thread.
		/// </summary>
		/// <value>A callback returning the available excerpts, or null when none can be read.</value>
		internal Func<IFolderEntry[], CancellationToken, Task<ScoutMail?>>? ReadConversationAsync { get; set; }

		/// <summary>
		/// Gets or sets the cache-only search for the first question and source validation for follow-ups.
		/// </summary>
		/// <value>A callback reporting query details and counts on the first search. Follow-ups return the same numbered sources or none if any are unavailable.</value>
		internal Func<string, ScoutSource[], IProgress<ScoutSearchProgress>?, CancellationToken, Task<ScoutSource[]>>? ReadSourcesAsync { get; set; }

		/// <summary>
		/// Captures the approved scope for the first cloud question in a My mail chat.
		/// </summary>
		internal Func<ScoutSearchSort, IProgress<ScoutSearchProgress>?, ScoutMailTools>? CreateMailTools { get; set; }

		/// <summary>
		/// Gets or sets the protected key store consulted only for an explicit Claude request.
		/// </summary>
		internal ClaudeKeys ClaudeStore { get; set; } = ClaudeKeys.Shared;

		Task<string> AskAsync (ScoutConnection selection, IReadOnlyList<(string Prompt, string Reply)> turns, string prompt,
			ScoutMail? context, ScoutMailTools? tools, CancellationToken cancellationToken, ScoutSummaryProgress? progress = null)
		{
			if (!selection.IsCloud)
				return new OpenAIChatClient (selection.Endpoint, transport).CompleteAsync (selection.Model, turns, prompt, context, cancellationToken, progress);

			if (selection.ClaudeKeyId is { } key)
				return new ClaudeClient (ClaudeStore.Read (key), transport).CompleteAsync (selection.Model, turns, prompt, context, tools, cancellationToken, progress);

			if (selection.ChatGPTAccount != null)
				return AskChatGPTAsync (selection, turns, prompt, context, tools, cancellationToken, progress);

#if SCOUT_COPILOT_PROVIDER
			if (selection.CopilotAccount != null)
				return AskCopilotAsync (selection, turns, prompt, context, tools, cancellationToken, progress);
#endif
			throw new InvalidOperationException ();
		}

		static string? RequestError (ScoutConnection selection, Exception error)
		{
			return error switch {
#if SCOUT_COPILOT_PROVIDER
				ScoutCopilotException => error.Message,
#endif
				_ when selection.ClaudeKeyId != null && ClaudeException.Describe (error) is { } message => message,
				_ when selection.ChatGPTAccount != null && ChatGPTException.IsExpected (error) => ChatGPTException.Describe (error),
				OperationCanceledException => Localization.Settings.ScoutTimeout,
				HttpRequestException http => OpenAIChatClient.RequestError (http),
				System.IO.IOException when !selection.IsCloud => Localization.Settings.ScoutUnavailable,
				JsonException => Localization.Settings.ScoutInvalidResponse,
				_ => null
			};
		}

		/// <summary>
		/// Sends only explicitly selected ChatGPT turns, with tools confined to the initial mail question.
		/// </summary>
		internal Func<ScoutConnection, IReadOnlyList<(string Prompt, string Reply)>, string, ScoutMail?, ScoutMailTools?, CancellationToken, ScoutSummaryProgress?, Task<string>>
			AskChatGPTAsync { get; set; } = new ChatGPTClient (ChatGPTAccounts.Shared).CompleteAsync;

#if SCOUT_COPILOT_PROVIDER
		readonly ScoutCopilotClient.Runtime summaryRuntime = new ScoutCopilotClient.Runtime ();
		Task runtimeStop = Task.CompletedTask;

		/// <summary>
		/// Sends an explicitly configured Copilot turn, with tools only for a new mailbox question.
		/// </summary>
		internal Func<ScoutConnection, IReadOnlyList<(string Prompt, string Reply)>, string, ScoutMail?, ScoutMailTools?, CancellationToken, ScoutSummaryProgress?, Task<string>>
			AskCopilotAsync { get; set; }
#endif

		/// <summary>
		/// Gets or sets the message-list navigation callback for a verified source, never a model-provided link.
		/// </summary>
		internal Func<ScoutSource, Task<bool>>? OpenSourceAsync { get; set; }

		/// <summary>
		/// Gets the most recent pending source click, cleared when its chat ends or navigation finishes.
		/// </summary>
		internal ScoutSource? OpeningSource { get; private set; }

		bool HasMailContext => chatMessage != null || chatConversation != null || sources != null;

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
#if SCOUT_COPILOT_PROVIDER
			AskCopilotAsync = (selection, turns, prompt, context, tools, token, progress) =>
				ScoutCopilotClient.CompleteAsync (selection, turns, prompt, context, tools, token, progress, progress == null ? null : summaryRuntime);
#endif

			InitializeComponent ();

			ManageUsage.Click += (_, _) => {
				if (!DesktopLauncher.Open ("https://chatgpt.com/settings/usage"))
					Status.Text = Localization.Settings.CannotOpenLinkInBrowser;
			};
			GeneralChat.IsCheckedChanged += OnContextChanged;
			ThisEmail.IsCheckedChanged += OnContextChanged;
			ThisConversation.IsCheckedChanged += OnContextChanged;
			MyMail.IsCheckedChanged += OnContextChanged;
			Prompt.AddHandler (KeyDownEvent, OnPromptKey, RoutingStrategies.Tunnel);
			Prompt.PropertyChanged += (_, e) => {
				if (e.Property == TextBox.TextProperty)
					Send.IsEnabled = Prompt.IsEnabled && !string.IsNullOrWhiteSpace (Prompt.Text);
			};
			Unloaded += (_, _) => {
				CloseChat ();
				StopSummaryRuntime ();
			};
		}

		/// <summary>
		/// Enables chat for a configured provider, or invites the user to set up Scout.
		/// </summary>
		/// <remarks>
		/// Changing the server or model clears the draft and history before either can reach another provider.
		/// Opening settings without changing the selection leaves the conversation intact.
		/// </remarks>
		internal void ShowConnection (ScoutConnection? selection)
		{
			if (selection is { IsConfigured: false })
				selection = null;

			if (connection == selection)
				return;

			ResetSummary (null, null);
			StopSummaryRuntime ();
			connection = selection;
			ConnectionChanged?.Invoke ();
			ChatGPTUsage.IsVisible = selection?.ChatGPTAccount != null;
			Chat.IsVisible = selection != null;
			Setup.IsVisible = selection == null;
			ClearChat ();

			if (IsEffectivelyVisible)
				FocusPanel ();
		}

		void StopSummaryRuntime ()
		{
#if SCOUT_COPILOT_PROVIDER
			if (connection?.CopilotAccount != null)
				runtimeStop = summaryRuntime.StopAsync ();
#endif
		}

		/// <summary>
		/// Cancels active Scout requests and waits for any reader runtime to exit before the window closes.
		/// </summary>
		internal Task StopAsync ()
		{
			ShowConnection (null);
#if SCOUT_COPILOT_PROVIDER
			return runtimeStop;
#else
			return Task.CompletedTask;
#endif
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
			if (HasMailContext)
				ClearChat ();
			else
				request?.Cancel ();
		}

		void ClearChat (MessageContent? email = null, IFolderEntry[]? thread = null, bool keepDraft = false, bool search = false)
		{
			var previous = request;

			request = null;
			previous?.Cancel ();
			chatMessage = email;
			chatConversation = thread;
			sources = search ? [] : null;
			OpeningSource = null;
			sourceRoot = null;
			mail = email == null ? null : ScoutMail.FromMessage (email);
			history.Clear ();
			Transcript.Children.Clear ();
			ClearSearchDetails ();

			if (!keepDraft) {
				Prompt.IsUndoEnabled = false;
				Prompt.Clear ();
				Prompt.IsUndoEnabled = true;
			}

			if (!search)
				ScopePicker.Area = default;

			if (!HasMailContext)
				GeneralChat.IsChecked = true;

			Status.Text = email != null && mail == null ? Localization.Shell.ScoutNoText : null;
			UpdateChat ();
		}

		void OnScopeChanged (object? sender, EventArgs e)
		{
			if (sources != null)
				ClearChat (search: true, keepDraft: history.Count == 0 && request == null);
		}

		/// <summary>
		/// Tracks the folder behind My mail independently of the main search bar.
		/// Following a source keeps the original scope for follow-ups. Other changes of
		/// search root invalidate both pending reads and previous answers.
		/// </summary>
		internal void SetFolder (Location? selected)
		{
			var previous = searchFolder;
			var area = ScopePicker.Area;

			// POP account nodes are aliases for the shared local Inbox, not IMAP caches.
			searchFolder = selected?.Account?.Provider == MailHost.Pop3 ? new Location (Destination.Inbox) : selected;
			ScopePicker.SetUnifiedInbox (selected?.Kind == Destination.UnifiedInbox);

			if (sources == null || previous == searchFolder)
				return;

			if (OpeningSource is { } citation && citation.Hit.Folder == searchFolder) {
				sourceRoot ??= previous;
				return;
			}

			if (searchFolder != null && area == ScopePicker.Area) {
				if (area.Scope == SearchScope.AllAccounts || (area.Scope == SearchScope.CurrentAccount && previous?.Account?.Id == searchFolder.Account?.Id))
					return;
			}

			ClearChat (search: searchFolder != null);
		}

		/// <summary>
		/// Captures eligible mailboxes for retrieval or source verification on the UI thread.
		/// The submission queue is never a source, even when selected directly.
		/// </summary>
		internal (Location Target, string Path)[] SearchFolders (FolderTreeView tree)
		{
			var root = sourceRoot ?? searchFolder;

			if (sources == null || root == null || !tree.ContainsLocation (root))
				return [];

			return tree.SearchFolders (root, ScopePicker.Area).Where (folder => folder.Target.Kind != Destination.Outbox).ToArray ();
		}

		void OnContextChanged (object? sender, RoutedEventArgs e)
		{
			if (sender is not RadioButton { IsChecked: true } selected)
				return;

			bool keepDraft = !HasMailContext && history.Count == 0 && request == null;

			if (selected == GeneralChat) {
				if (!HasMailContext)
					return;

				ClearChat ();
			} else if (selected == ThisEmail && ShareableMessage () is { } email) {
				ClearChat (email: email, keepDraft: keepDraft);
			} else if (selected == ThisConversation && SelectedConversation () is { } thread) {
				ClearChat (thread: thread, keepDraft: keepDraft);
			} else if (selected == MyMail && ReadSourcesAsync != null && OpenSourceAsync != null) {
				ClearChat (search: true, keepDraft: keepDraft);
			} else {
				ClearChat ();
				Status.Text = Localization.Shell.ScoutMessageChanged;
			}
		}

		void UpdateChat ()
		{
			bool outbox = sources != null && searchFolder?.Kind == Destination.Outbox &&
				ScopePicker.Area.Scope is SearchScope.CurrentFolder or SearchScope.Subfolders;

			Welcome.IsVisible = Transcript.Children.Count == 0;
			Conversation.IsVisible = !Welcome.IsVisible;
			NewChat.IsVisible = Conversation.IsVisible || HasMailContext;
			Description.Text = connection == null ? Localization.Shell.ScoutWelcome :
				sources != null ? Localization.Shell.ScoutMyMailWelcome :
				chatConversation != null ? Localization.Shell.ScoutConversationWelcome :
				chatMessage != null ? Localization.Shell.ScoutMessageWelcome : Localization.Shell.ScoutChatWelcome;

			if (sources != null) {
				ChatNotice.Text = outbox ? Localization.Shell.ScoutOutboxNotice :
					sources.Length > 0 ? Localization.Shell.ScoutMyMailFollowUp :
					connection?.ClaudeKeyId != null ? Localization.Shell.ScoutClaudeSearch :
					connection?.ChatGPTAccount != null ? Localization.Shell.ScoutChatGPTSearch :
					connection?.CopilotAccount != null ? Localization.Shell.ScoutCopilotSearch : Localization.Shell.ScoutMyMailNotice;
			} else if (chatConversation != null) {
				ChatNotice.Text = mail is { Partial: true } ? string.Format (Localization.Shell.ScoutConversationPartial, mail.Messages.Length, chatConversation.Length) :
					Localization.Shell.ScoutConversationNotice;
			} else {
				ChatNotice.Text = mail == null ? Localization.Shell.ScoutChatNotice :
					mail.Partial ? Localization.Shell.ScoutTruncated : Localization.Shell.ScoutMessageNotice;
			}

			UpdateContexts ();
			Prompt.IsReadOnly = Cancel.IsVisible = request != null;
			Prompt.IsEnabled = !outbox && (chatMessage == null || mail != null);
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
			var email = connection != null ? ShareableMessage () : null;
			var thread = connection != null ? SelectedConversation () : null;
			var single = thread == null ? email : null;

			if (summary != null && (!ReferenceEquals (summaryMessage, single) || !ReferenceEquals (summaryConversation, thread)))
				ResetSummary (single, thread);

			ThisEmail.IsEnabled = email != null;
			ThisConversation.IsEnabled = thread != null;
			MyMail.IsEnabled = connection != null && ReadSourcesAsync != null && OpenSourceAsync != null;

			if (connection?.IsCloud == true && CreateMailTools == null)
				MyMail.IsEnabled = false;
		}

		/// <summary>
		/// Offers suggestions for one reply until its composer closes. Changing the provider
		/// closes any preview so neither instructions nor suggestions cross accounts.
		/// </summary>
		internal void AttachReply (Window owner, Button launcher, ScoutReplyPopup popup, ReadOnlyMemory<char> body)
		{
			Action refresh = () => {
				launcher.IsVisible = connection != null && !body.IsEmpty;
				popup.Configure (this, connection, body);
			};

			refresh ();
			ConnectionChanged += refresh;
			launcher.Click += (_, _) => popup.ShowPrompt ();
			owner.Closed += (_, _) => {
				ConnectionChanged -= refresh;
				popup.IsOpen = false;
			};
		}

		/// <summary>
		/// Requests a single reply without chat history or mailbox tools. An expected provider
		/// failure returns a localized error instead of any provisional text.
		/// </summary>
		internal async Task<(string? Reply, string? Error)> DraftReplyAsync (ScoutConnection selection, ScoutMail mail, string prompt,
			ScoutSummaryProgress progress, CancellationToken cancellationToken)
		{
			try {
				var reply = await AskAsync (selection, [], prompt, mail with { DraftingReply = true }, null, cancellationToken, progress);

				return string.IsNullOrWhiteSpace (reply) ? (null, Localization.Settings.ScoutInvalidResponse) : (reply.Trim (), null);
			} catch (Exception ex) when (RequestError (selection, ex) is { } message) {
				return (null, message);
			}
		}

		/// <summary>
		/// Connects the reader's summary bar to the selected Scout provider. Summarizing
		/// neither reads nor replaces the chat; only Ask Scout opens a follow-up chat.
		/// </summary>
		internal void AttachSummary (ScoutSummaryBar bar, ToggleButton launcher)
		{
			summary = bar;
			bar.Summarize.Click += async (_, _) => await SummarizeAsync (bar);
			bar.Cancel.Click += (_, _) => ResetSummary (summaryMessage, summaryConversation);
			bar.Ask.Click += async (_, _) => await FollowUpAsync (bar, launcher);
			bar.Unloaded += (_, _) => ResetSummary (null, null);
			bar.Loaded += (_, _) => RefreshMessage ();
			UpdateContexts ();
		}

		void ResetSummary (MessageContent? email, IFolderEntry[]? thread)
		{
			var previous = summarizing;

			summarizing = null;
			previous?.Cancel ();
			summaryMessage = email;
			summaryConversation = thread;
			summaryContext = null;
			summary?.Reset (email != null || thread != null ? connection : null, thread != null);
		}

		bool SummaryIsCurrent ()
		{
			return ReferenceEquals (summaryConversation, SelectedConversation ()) &&
				(summaryConversation != null || (summaryMessage != null && ReferenceEquals (summaryMessage, ShareableMessage ())));
		}

		async Task SummarizeAsync (ScoutSummaryBar bar)
		{
			if (summarizing != null || connection is not { } selection)
				return;

			if (!SummaryIsCurrent ()) {
				RefreshMessage ();
				return;
			}

			if (bar.Reply != null) {
				bar.ToggleDetails ();
				return;
			}

			using var timing = ActionTiming.Start ("Scout.Summarize");
			using var stop = new CancellationTokenSource ();
			var thread = summaryConversation;
			var progress = new ScoutSummaryProgress (timing, selection.SupportsLowEffort, text => {
				if (summarizing == stop && SummaryIsCurrent ())
					bar.ShowPreview (text);
			});
			ScoutMail? context = null;
			string? reply = null, error = null;

			summarizing = stop;
			bar.ShowProgress ();

			try {
				if (thread != null && ReadConversationAsync is { } read)
					context = await read (thread, stop.Token);
				else if (summaryMessage != null)
					context = ScoutMail.FromMessage (summaryMessage);

				if (summarizing != stop)
					return;

				if (!SummaryIsCurrent ()) {
					RefreshMessage ();
					return;
				}

				if (context == null) {
					timing.Mark ("no-text");
					error = thread != null ? Localization.Shell.ScoutNoThreadText : Localization.Shell.ScoutNoText;
				} else {
					var prompt = thread != null ? Localization.Shell.ScoutSummarizeConversationPrompt : Localization.Shell.ScoutSummarizePrompt;

					timing.Mark ("body-ready");
					reply = await AskAsync (selection, [], prompt, context, null, stop.Token, progress);
				}
			} catch (Exception ex) when (thread != null && context == null && MainWindow.IsConnectionError (ex)) {
				error = Localization.Shell.ScoutConversationError;
			} catch (Exception ex) when (RequestError (selection, ex) is { } message) {
				error = message;
			}

			if (summarizing != stop) {
				timing.Mark ("canceled");
				return;
			}

			summarizing = null;
			timing.Mark (reply == null ? "failed" : "completed");

			if (!SummaryIsCurrent ()) {
				RefreshMessage ();
			} else if (reply == null || context == null) {
				bar.Reset (selection, thread != null, error);
			} else {
				summaryContext = context;
				bar.ShowReply (reply, context, thread);
			}
		}

		async Task FollowUpAsync (ScoutSummaryBar bar, ToggleButton launcher)
		{
			if (bar.Reply is not { } reply || summaryContext is not { } context || !SummaryIsCurrent ())
				return;

			var prompt = context.IsConversation ? Localization.Shell.ScoutSummarizeConversationPrompt : Localization.Shell.ScoutSummarizePrompt;

			if (ReferenceEquals (mail, context) && history.Count > 0 && history[0] == (prompt, reply)) {
				launcher.IsChecked = true;
				Prompt.Focus ();
				return;
			}

			if (request != null || history.Count > 0 || !string.IsNullOrEmpty (Prompt.Text)) {
				if (await MessageBox.ShowAsync (TopLevel.GetTopLevel (bar) as Window, Localization.Shell.ScoutSummaryReplaceChat,
					Localization.Shell.AskScout, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;
			}

			if (!ReferenceEquals (summaryContext, context) || !SummaryIsCurrent ())
				return;

			launcher.IsChecked = true;
			ClearChat ();
			(context.IsConversation ? ThisConversation : ThisEmail).IsChecked = true;

			if (!ReferenceEquals (chatMessage, summaryMessage) || !ReferenceEquals (chatConversation, summaryConversation))
				return;

			mail = context;
			history.Add ((prompt, reply));
			AddMessage (Localization.Settings.Scout, reply);
			UpdateChat ();
			Prompt.Focus ();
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

		async void OnOpenSource (object? sender, RoutedEventArgs e)
		{
			if (sender is not Button { Tag: ScoutSource citation } button || OpenSourceAsync == null || sources == null)
				return;

			bool opened;

			OpeningSource = citation;
			button.IsEnabled = false;

			try {
				opened = await OpenSourceAsync (citation);
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is MailKit.FolderNotFoundException) {
				opened = false;
			} finally {
				button.IsEnabled = true;
			}

			if (ReferenceEquals (OpeningSource, citation)) {
				OpeningSource = null;

				if (!opened)
					Status.Text = Localization.Shell.ScoutSourceUnavailable;
				else if (Status.Text == Localization.Shell.ScoutSourceUnavailable)
					Status.Text = null;
			}
		}

		void AddMessage (string speaker, string text, ScoutSource[]? citations = null)
		{
			var label = new TextBlock { Text = speaker, FontWeight = FontWeight.SemiBold };
			var message = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
			var item = new StackPanel { Spacing = 4, Children = { label, message } };

			AutomationProperties.SetLiveSetting (message, AutomationLiveSetting.Polite);

			if (citations != null) {
				item.Children.Add (new TextBlock { Text = Localization.Shell.ScoutSources, FontWeight = FontWeight.SemiBold });

				for (int i = 0; i < citations.Length; i++) {
					var hit = citations[i].Hit;
					var title = new TextBlock { Text = $"[{i + 1}] {hit.Subject}", TextTrimming = TextTrimming.CharacterEllipsis };
					var button = new Button { Content = title, Tag = citations[i], HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };

					AutomationProperties.SetName (button, title.Text);
					ToolTip.SetTip (button, $"{hit.Subject}\n{hit.Sender}\n{hit.Received:g}   {hit.Path}");
					button.Click += OnOpenSource;
					item.Children.Add (button);
				}
			}

			Transcript.Children.Add (item);
			Dispatcher.UIThread.Post (() => {
				// Show short replies in full, but start long replies at the first line.
				if (item.Parent == Transcript && Conversation.IsEffectivelyVisible)
					item.BringIntoView (new Rect (0, 0, item.Bounds.Width, Math.Min (item.Bounds.Height, Conversation.Viewport.Height)));
			}, DispatcherPriority.Loaded);
		}

		void ClearSearchDetails ()
		{
			searchProgress = null;
			SearchDetails.Flyout?.Hide ();
			SearchDetails.IsVisible = false;
			SearchDetailsText.Text = null;
		}

		void ShowSearchDetails (ScoutSearchProgress progress)
		{
			var lines = new List<string> {
				string.Format (Localization.Shell.ScoutSearchScope, ScopePicker.ScopeLabel.Text, progress.FolderCount)
			};

			if (ScopePicker.Area is { Scope: not SearchScope.CurrentFolder, IncludeJunkAndTrash: true })
				lines.Add (Localization.Folders.IncludeJunkAndTrash);

			if (progress.Filters.Length > 0)
				lines.Add (string.Format (Localization.Shell.ScoutSearchFilters, progress.Filters));

			if (progress.Sort != ScoutSearchSort.Relevance)
				lines.Add (progress.Sort == ScoutSearchSort.Newest ? Localization.MessageList.NewestOnTop : Localization.MessageList.OldestOnTop);

			lines.Add (string.Format (Localization.Shell.ScoutSearchKeywords, string.Join (", ", progress.Keywords)));
			if (progress.SemanticQueries.Count > 0) {
				lines.Add (Localization.Shell.ScoutSemanticQueries);
				lines.AddRange (progress.SemanticQueries);
			}

			SearchDetailsText.Text = string.Join (Environment.NewLine, lines);
			SearchDetails.IsVisible = true;
		}

		async Task SendAsync ()
		{
			var prompt = Prompt.Text;

			if (request != null || connection == null || !Prompt.IsEnabled || string.IsNullOrWhiteSpace (prompt) || !CheckContext ())
				return;

			var selection = connection;
			var thread = chatConversation;
			var evidence = sources;
			var context = mail;
			bool cloud = selection.IsCloud;
			using var stop = new CancellationTokenSource ();
			string? reply = null, error = null;

			request = stop;
			AddMessage (Localization.Shell.ScoutYou, prompt);
			Prompt.Clear ();
			Status.Text = null;
			SearchCount.Text = null;
			SearchingDoodle.IsVisible = evidence is { Length: 0 };
			ActivityText.Text = evidence switch {
				{ Length: 0 } => Localization.Shell.ScoutSearchingMail,
				not null => Localization.Shell.ScoutCheckingSources,
				_ when thread != null && mail == null => Localization.Shell.ScoutReadingConversation,
				_ => Localization.Shell.ScoutThinking
			};
			UpdateChat ();
			Prompt.Focus ();

			try {
				if (evidence != null) {
					if (evidence.Length == 0) {
						ClearSearchDetails ();
						searchProgress = new Progress<ScoutSearchProgress> ();
						searchProgress.ProgressChanged += (sender, progress) => {
							if (sender != searchProgress || stop.IsCancellationRequested)
								return;

							if (cloud || !SearchDetails.IsVisible)
								ShowSearchDetails (progress);

							if (request == stop && evidence is { Length: 0 } && progress.Examined > 0)
								SearchCount.Text = string.Format (Localization.Shell.ScoutMessagesChecked, progress.Examined);
						};
					}

					ScoutSource[] found;

					if (cloud && evidence.Length == 0) {
						if (CreateMailTools?.Invoke (ScoutSearch.SortFor (prompt), searchProgress) is { } tools) {
							var answer = await AskAsync (selection, history, prompt, null, tools, stop.Token);

							found = tools.Sources (answer);
							if (found.Length > 0)
								reply = answer;
						} else {
							found = [];
							error = Localization.Shell.ScoutSearchError;
						}
					} else {
						var progress = evidence.Length == 0 ? searchProgress : null;

						found = ReadSourcesAsync == null ? [] : await ReadSourcesAsync (prompt, evidence, progress, stop.Token);
					}

					if (request != stop)
						return;

					stop.Token.ThrowIfCancellationRequested ();

					if (found.Length == 0) {
						error ??= evidence.Length == 0 ? Localization.Shell.ScoutNoSources : Localization.Shell.ScoutSourceUnavailable;
					} else {
						evidence = found;
						context = ScoutMail.FromSources (found);
					}
				} else if (thread != null && mail == null && ReadConversationAsync != null) {
					context = await ReadConversationAsync (thread, stop.Token);

					if (request != stop || !CheckContext ())
						return;

					stop.Token.ThrowIfCancellationRequested ();

					mail = context;
					UpdateChat ();
				}

				if (thread != null && mail == null) {
					error = Localization.Shell.ScoutNoThreadText;
				} else if (error == null && reply == null) {
					SearchCount.Text = null;
					SearchingDoodle.IsVisible = false;
					ActivityText.Text = Localization.Shell.ScoutThinking;

					reply = await AskAsync (selection, history, prompt, context, null, stop.Token);
				}
			} catch (Exception ex) when (RequestError (selection, ex) is { } message) {
				error = message;
			} catch (Exception ex) when (evidence != null && (MainWindow.IsConnectionError (ex) || SemanticModel.IsRuntimeError (ex) ||
				ex is MailKit.FolderNotFoundException or ArgumentException)) {
				error = Localization.Shell.ScoutSearchError;
			} catch (Exception ex) when (thread != null && MainWindow.IsConnectionError (ex)) {
				error = Localization.Shell.ScoutConversationError;
			}

			if (request != stop || !CheckContext ())
				return;

			request = null;
			Status.Text = stop.IsCancellationRequested ? null : error;

			if (reply != null && !stop.IsCancellationRequested) {
				sources = evidence;
				history.Add ((prompt, reply));
				AddMessage (Localization.Settings.Scout, reply, sources);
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
