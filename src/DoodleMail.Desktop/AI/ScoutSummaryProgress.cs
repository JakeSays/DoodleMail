// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Coalesces provisional assistant text for one explicit reader request. Only the
	/// provider's completed answer can replace the preview and enter a follow-up chat.
	/// </summary>
	internal sealed class ScoutSummaryProgress
	{
		readonly StringBuilder text = new StringBuilder ();
		readonly Action<string> preview;
		bool pending;

		/// <summary>
		/// Borrows the caller's timing scope and delivers previews on the UI thread.
		/// </summary>
		internal ScoutSummaryProgress (ActionTiming timing, bool lowEffort, Action<string> preview)
		{
			Timing = timing;
			LowEffort = lowEffort;
			this.preview = preview;
		}

		/// <summary>
		/// Gets the timing record for provider milestones, never for model output.
		/// </summary>
		internal ActionTiming Timing { get; }

		/// <summary>
		/// Gets whether the selected provider's model catalog advertised low effort.
		/// </summary>
		internal bool LowEffort { get; }

		/// <summary>
		/// Accepts assistant text deltas from any thread, bounding provisional rendering
		/// independently of the provider's complete response.
		/// </summary>
		internal void Report (string delta)
		{
			lock (text) {
				if (delta.Length == 0 || text.Length >= 8192)
					return;

				if (text.Length == 0)
					Timing.Mark ("first-text");

				text.Append (ScoutMail.Clip (delta, 8192 - text.Length));
				if (pending)
					return;

				pending = true;
			}

			Dispatcher.UIThread.Post (Flush, DispatcherPriority.Background);
		}

		void Flush ()
		{
			string snapshot;

			lock (text) {
				snapshot = text.ToString ();
				pending = false;
			}

			preview (snapshot);
		}
	}
}
