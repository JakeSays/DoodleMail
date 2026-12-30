// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays an on-demand Scout summary above the message, outside the email's HTML.
	/// </summary>
	internal partial class ScoutSummaryBar : UserControl
	{
		bool conversation;

		/// <summary>
		/// Creates a hidden summary bar without requesting any mail or model output.
		/// </summary>
		public ScoutSummaryBar ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Gets the original reply for an explicit follow-up, even while the card is collapsed.
		/// </summary>
		internal string? Reply { get; private set; }

		/// <summary>
		/// Requests the original message at a position in the summarized branch, not a folder index.
		/// </summary>
		internal event Action<IFolderEntry[], int>? SourceOpened;

		/// <summary>
		/// Discards the previous result and offers a summary for the current reader selection.
		/// </summary>
		internal void Reset (ScoutConnection? selection, bool conversation, string? error = null)
		{
			this.conversation = conversation;
			Reply = null;
			Points.Text = null;
			Error.Text = error;
			SourceLinks.Children.Clear ();
			Sources.IsVisible = false;
			Cancel.IsVisible = Details.IsVisible = Chevron.IsVisible = false;
			Summarize.IsEnabled = true;
			IsVisible = selection != null;

			if (selection == null)
				return;

			var format = conversation ? Localization.Shell.ScoutSummarizeConversationTip : Localization.Shell.ScoutSummarizeTip;
			var tip = string.Format (format, ScoutMail.MaxText, selection.ProviderName);

			SetTitle (conversation ? Localization.Shell.ScoutSummarizeConversation : Localization.Shell.ScoutSummarizeEmail);
			ToolTip.SetTip (Summarize, tip);
			AutomationProperties.SetHelpText (Summarize, tip);
		}

		void SetTitle (string title)
		{
			Title.Text = title;
			AutomationProperties.SetName (Summarize, title);
		}

		/// <summary>
		/// Shows progress and prevents a second click from starting another request.
		/// </summary>
		internal void ShowProgress ()
		{
			Error.Text = null;
			Partial.IsVisible = Footer.IsVisible = false;
			Cancel.IsVisible = true;
			Summarize.IsEnabled = false;
			SetTitle (conversation ? Localization.Shell.ScoutSummarizingConversation : Localization.Shell.ScoutSummarizing);
		}

		/// <summary>
		/// Shows provisional plain text without enabling follow-ups or marking it complete.
		/// </summary>
		internal void ShowPreview (string reply)
		{
			var lines = reply.ReplaceLineEndings ("\n").Split ('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

			Points.Text = string.Join (Environment.NewLine, lines.Select (line =>
				"\u2022  " + (line.StartsWith ("- ") || line.StartsWith ("* ") || line.StartsWith ("\u2022 ") ? line[2..] : line)));
			Details.IsVisible = true;
		}

		/// <summary>
		/// Replaces any provisional output with the provider's completed reply.
		/// </summary>
		internal void ShowReply (string reply, ScoutMail context, IFolderEntry[]? members)
		{
			Reply = reply;
			ShowPreview (reply);
			Partial.IsVisible = context.Partial;
			Partial.Text = members == null ? Localization.Shell.ScoutSummaryPartial :
				string.Format (Localization.Shell.ScoutConversationPartial, context.Messages.Length, members.Length);

			if (members != null) {
				foreach (int position in context.ConversationPositions) {
					var entry = members[position];
					var label = $"[{SourceLinks.Children.Count + 1}]";
					var button = new Button { Content = label, Padding = new Thickness (6, 3), Margin = new Thickness (0, 0, 4, 4) };
					var details = $"{entry.Sender}  {((IMessageListItem) entry).Received:g}\n{entry.Subject}";

					AutomationProperties.SetName (button, $"{label} {details}");
					ToolTip.SetTip (button, details);
					button.Click += (_, _) => SourceOpened?.Invoke (members, position);
					SourceLinks.Children.Add (button);
				}

				Sources.IsVisible = SourceLinks.Children.Count > 0;
			}

			Cancel.IsVisible = false;
			Summarize.IsEnabled = Chevron.IsVisible = Footer.IsVisible = true;
			Chevron.RenderTransform = null;
			SetTitle (Localization.Shell.ScoutSummary);
			ToolTip.SetTip (Summarize, null);
			AutomationProperties.SetHelpText (Summarize, null);
		}

		/// <summary>
		/// Expands or collapses the existing reply without contacting the provider again.
		/// </summary>
		internal void ToggleDetails ()
		{
			Details.IsVisible = !Details.IsVisible;
			Chevron.RenderTransform = Details.IsVisible ? null : new RotateTransform (180);
		}
	}
}
