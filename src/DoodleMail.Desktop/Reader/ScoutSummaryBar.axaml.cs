// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays an on-demand Scout summary above the message, outside the email's HTML.
	/// </summary>
	internal partial class ScoutSummaryBar : UserControl
	{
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
		/// Discards the previous result and offers a new request only for a shareable email.
		/// </summary>
		internal void Reset (ScoutConnection? selection, string? error = null)
		{
			Reply = null;
			Points.Text = null;
			Error.Text = error;
			Cancel.IsVisible = Details.IsVisible = Chevron.IsVisible = false;
			Summarize.IsEnabled = true;
			IsVisible = selection != null;

			if (selection == null)
				return;

			var provider = selection.ClaudeKeyId != null ? "Claude" : selection.ChatGPTAccount != null ? "ChatGPT" :
				selection.CopilotAccount != null ? "GitHub Copilot" : selection.Endpoint;
			var tip = string.Format (Localization.Shell.ScoutSummarizeTip, ScoutMail.MaxText, provider);

			SetTitle (Localization.Shell.ScoutSummarizeEmail);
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
			Cancel.IsVisible = true;
			Summarize.IsEnabled = false;
			SetTitle (Localization.Shell.ScoutSummarizing);
		}

		/// <summary>
		/// Shows the reply as selectable plain text, never as markup or executable links.
		/// </summary>
		internal void ShowReply (string reply, bool partial)
		{
			var lines = reply.ReplaceLineEndings ("\n").Split ('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

			Reply = reply;
			Points.Text = string.Join (Environment.NewLine, lines.Select (line =>
				"\u2022  " + (line.StartsWith ("- ") || line.StartsWith ("* ") || line.StartsWith ("\u2022 ") ? line[2..] : line)));
			Partial.IsVisible = partial;
			Cancel.IsVisible = false;
			Summarize.IsEnabled = Chevron.IsVisible = true;
			SetTitle (Localization.Shell.ScoutSummary);
			ToolTip.SetTip (Summarize, null);
			AutomationProperties.SetHelpText (Summarize, null);
			ToggleDetails ();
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
