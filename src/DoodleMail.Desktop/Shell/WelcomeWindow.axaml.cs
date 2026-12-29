// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes an optional feature offered once, independently of the application version.
	/// </summary>
	/// <param name="Id">Stable key for the welcome decision.</param>
	/// <param name="Heading">Benefit presented to the user.</param>
	/// <param name="Description">Example of using the feature.</param>
	/// <param name="Offer">Opt-in label including any download size.</param>
	/// <param name="Details">Privacy, storage and account scope of the opt-in.</param>
	/// <param name="Setting">Existing preference that records a choice made outside the welcome dialog.</param>
	/// <param name="Installed">Recognizes installations that predate the preference.</param>
	/// <param name="InstallAsync">Optional component download and verification, before activation.</param>
	/// <param name="Enable">Applies existing-account choices and defaults in the same settings edit as acceptance.</param>
	/// <param name="AccountAdded">Applies the saved default to a new account, returning whether to refresh the feature.</param>
	internal sealed record WelcomeFeature (string Id, string Heading, string Description, string Offer, string Details,
		string Setting, Func<bool> Installed, Func<Preferences, IProgress<int>, CancellationToken, Task>? InstallAsync,
		Action<Preferences, IReadOnlyList<MailAccount>> Enable, Func<Preferences, MailAccount, bool>? AccountAdded = null)
	{
		/// <summary>
		/// Gets the optional prerequisite check. An unavailable offer is deferred, not dismissed.
		/// </summary>
		internal Func<bool>? Available { get; init; }

		/// <summary>
		/// Offers a new feature once and returns whether it was enabled during this visit.
		/// </summary>
		internal async Task<bool> ShowAsync (Window owner, Preferences preferences, IReadOnlyList<MailAccount> accounts)
		{
			if (Installed () || !preferences.CanOfferFeature (Id, Setting) || Available?.Invoke () == false)
				return false;

			var window = new WelcomeWindow (this, preferences, accounts);

			if (await window.ShowDialog<bool> (owner))
				return true;

			if (owner.IsVisible)
				preferences.RecordFeatureChoice (Id, false);

			return false;
		}
	}

	/// <summary>
	/// Presents one optional feature. Closing without opting in dismisses only this offer.
	/// </summary>
	internal partial class WelcomeWindow : Window
	{
		CancellationTokenSource? download;

		/// <summary>
		/// Creates the welcome controls for the XAML loader.
		/// </summary>
		public WelcomeWindow ()
		{
			InitializeComponent ();

			Opened += (_, _) => OptIn.Focus ();
			CancelDownload.Click += (_, _) => download?.Cancel ();
			KeyDown += (_, e) => {
				if (e.Key == Key.Escape) {
					e.Handled = true;
					if (download != null)
						download.Cancel ();
					else
						Close (false);
				}
			};
			Closed += (_, _) => download?.Cancel ();
		}

		/// <summary>
		/// Shows the opt-in with the accounts already configured on this computer.
		/// </summary>
		internal WelcomeWindow (WelcomeFeature feature, Preferences preferences, IReadOnlyList<MailAccount> accounts) : this ()
		{
			Heading.Text = feature.Heading;
			Description.Text = feature.Description;
			Offer.Text = feature.Offer;
			Details.Text = feature.Details;
			AutomationProperties.SetName (OptIn, feature.Offer);
			OptIn.IsCheckedChanged += (_, _) => {
				ContinueButton.Content = OptIn.IsChecked != true ? Localization.Common.Continue :
					feature.InstallAsync != null ? Localization.Shell.DownloadAndEnable : Localization.Shell.Enable;
				Feedback.Text = null;
			};
			ContinueButton.Click += async (_, _) => {
				if (OptIn.IsChecked == true)
					await EnableAsync (feature, preferences, accounts);
				else
					Close (false);
			};
		}

		async Task EnableAsync (WelcomeFeature feature, Preferences preferences, IReadOnlyList<MailAccount> accounts)
		{
			using var request = new CancellationTokenSource (TimeSpan.FromMinutes (10));
			var progress = new Progress<int> (percent => {
				if (download == request) {
					Download.Value = percent;
					Feedback.Text = percent == 100 ? Localization.Shell.VerifyingDownload : string.Format (Localization.Shell.Downloading, percent);
				}
			});

			download = request;
			OptIn.IsEnabled = ContinueButton.IsEnabled = false;
			Download.Value = 0;
			Download.IsVisible = CancelDownload.IsVisible = feature.InstallAsync != null;
			Feedback.Text = Localization.Shell.Preparing;

			try {
				if (feature.InstallAsync != null)
					await feature.InstallAsync (preferences, progress, request.Token);

				request.Token.ThrowIfCancellationRequested ();
				preferences.Update (edit => {
					feature.Enable (edit, accounts);
					edit.RecordFeatureChoice (feature.Id, true);
				});
			} catch (OperationCanceledException) {
				ContinueButton.Content = Localization.Common.Retry;
				Feedback.Text = Localization.Shell.SetupCanceledOrTimedOutRetryOrUncheck;
				return;
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException) {
				ContinueButton.Content = Localization.Common.Retry;
				Feedback.Text = string.Format (Localization.Shell.CouldNotEnableThisFeatureRetryOrUncheck, ex.Message);
				return;
			} finally {
				download = null;
				OptIn.IsEnabled = ContinueButton.IsEnabled = true;
				Download.IsVisible = CancelDownload.IsVisible = false;
			}

			Close (true);
		}
	}
}
