// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Asks about one capability with no accounts preselected. Closing the window denies the request.
	/// </summary>
	internal partial class AgentConsentWindow : Window
	{
		readonly HashSet<string> selected = [];

		/// <summary>
		/// Creates the permission dialog with denial as the initial focus.
		/// </summary>
		public AgentConsentWindow ()
		{
			InitializeComponent ();
			Opened += (_, _) => Deny.Focus ();
			Deny.Click += (_, _) => Close ();
			Once.Click += (_, _) => Close (new AgentGrant (selected, false));
			Connection.Click += (_, _) => Close (new AgentGrant (selected, true));
		}

		/// <summary>
		/// Shows the unverified client label separately from the desktop-defined action and account choices.
		/// </summary>
		internal async Task<AgentGrant?> AskAsync (Window owner, string name, AgentRequest request, string? detail,
			Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			var label = new string (name.Where (c => char.IsAsciiLetterOrDigit (c) || " ._-".Contains (c)).ToArray ());

			Client.Text = $"Reported name (not verified): {label}";
			Permission.Text = request.Permission;
			Details.IsVisible = detail != null;
			Detail.Text = detail;

			foreach (var (id, account) in accounts) {
				var choice = new CheckBox { Content = new TextBlock { Text = account, TextWrapping = Avalonia.Media.TextWrapping.Wrap } };

				choice.IsCheckedChanged += (_, _) => {
					if (choice.IsChecked == true)
						selected.Add (id);
					else
						selected.Remove (id);

					Once.IsEnabled = Connection.IsEnabled = selected.Count > 0;
				};

				Accounts.Children.Add (choice);
			}

			using var registration = cancellationToken.Register (() => Dispatcher.UIThread.Post (() => {
				if (IsVisible)
					Close ();
			}));

			cancellationToken.ThrowIfCancellationRequested ();

			return await ShowDialog<AgentGrant?> (owner);
		}
	}
}
