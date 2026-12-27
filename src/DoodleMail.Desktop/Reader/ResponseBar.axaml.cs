// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers replying and forwarding in the header of an open message.
	/// </summary>
	internal sealed partial class ResponseBar : UserControl
	{
		/// <summary>
		/// Creates the buttons.
		/// </summary>
		public ResponseBar ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Raised when the user chooses a response.
		/// </summary>
		internal event Action<ResponseKind>? ResponseRequested;

		void OnRespond (object? sender, RoutedEventArgs e)
		{
			// The header around the buttons folds the message.
			e.Handled = true;
			ResponseRequested?.Invoke (sender == ForwardInline ? ResponseKind.Forward : sender == ForwardAttachment ? ResponseKind.ForwardAttachment :
				sender == ReplyAll ? ResponseKind.ReplyAll : ResponseKind.Reply);
		}

		void OnForwardMenu (object? sender, RoutedEventArgs e)
		{
			e.Handled = true;
			Forward.ContextMenu?.Open (Forward);
		}
	}
}
