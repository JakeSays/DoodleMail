// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class WelcomeWindowTests
	{
		string directory = null!;
		string model = null!;
		Preferences preferences = null!;
		WelcomeFeature feature = null!;

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateTempSubdirectory ().FullName;
			model = Path.Combine (directory, "model.bin");
			preferences = new Preferences (Path.Combine (directory, "settings.json"));
			feature = new SemanticSearchSetup (model, Index).CreateOffer ();
		}

		[TearDown]
		public void TearDown ()
		{
			Directory.Delete (directory, true);
		}

		SemanticIndex Index (Guid? account) => new SemanticIndex (directory, account);

		static void Click (Button button)
		{
			button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
		}

		[AvaloniaTest]
		public async Task AgentOfferWaitsForAnAssistantAndRequiresExplicitOptIn ()
		{
			var owner = new Window ();
			bool available = false;
			var offer = AgentClient.CreateOffer () with { Available = () => available };

			try {
				owner.Show ();
				Assert.That (await offer.ShowAsync (owner, preferences, []), Is.False);
				available = true;
				var result = offer.ShowAsync (owner, preferences, []);
				var dialog = owner.OwnedWindows.OfType<WelcomeWindow> ().Single ();

				Assert.That (preferences.Get<bool> ("agentAccess"), Is.False);
				Assert.That (dialog.OptIn.IsChecked, Is.False);
				dialog.OptIn.IsChecked = true;
				Click (dialog.ContinueButton);
				Assert.That (await result, Is.True);
				Assert.That (preferences.Get<bool> ("agentAccess"), Is.True);
				Assert.That (preferences.CanOfferFeature (offer.Id, offer.Setting), Is.False);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task ContinuingWithoutOptingInDismissesOnlyThisOffer ()
		{
			var owner = new Window ();
			var other = feature with { Id = "anotherFeature", Setting = "anotherSetting", InstallAsync = null };
			bool downloaded = false;

			feature = feature with { InstallAsync = (_, _, _) => {
				downloaded = true;
				return Task.CompletedTask;
			} };

			try {
				owner.Show ();
				var result = feature.ShowAsync (owner, preferences, []);
				var dialog = owner.OwnedWindows.OfType<WelcomeWindow> ().Single ();

				Assert.That (dialog.OptIn.IsChecked, Is.False);
				Click (dialog.ContinueButton);
				Assert.That (await result, Is.False);
				Assert.That (downloaded, Is.False);
				Assert.That (Index (null).Enabled, Is.False);
				Assert.That (preferences.IndexNewAccounts, Is.False);
				Assert.That (feature.ShowAsync (owner, preferences, []).IsCompletedSuccessfully, Is.True);

				result = other.ShowAsync (owner, preferences, []);
				owner.OwnedWindows.OfType<WelcomeWindow> ().Single ().Close ();
				Assert.That (await result, Is.False);
				Assert.That (preferences.CanOfferFeature (other.Id, other.Setting), Is.False);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task CancelingAnInFlightDownloadCannotActivateTheFeature ()
		{
			var owner = new Window ();
			var finished = new TaskCompletionSource ();
			CancellationToken request = default;

			feature = feature with { InstallAsync = (settings, _, token) => {
				settings.PrepareSemanticModelDownload ();
				request = token;
				return finished.Task;
			} };

			try {
				owner.Show ();
				var result = feature.ShowAsync (owner, preferences, []);
				var dialog = owner.OwnedWindows.OfType<WelcomeWindow> ().Single ();

				dialog.OptIn.IsChecked = true;
				Click (dialog.ContinueButton);
				Assert.That (dialog.ContinueButton.IsEnabled, Is.False);
				Click (dialog.CancelDownload);
				Assert.That (request.IsCancellationRequested, Is.True);

				// A download may finish before the cancellation reaches its worker.
				finished.SetResult ();
				await Task.Yield ();
				Assert.That (dialog.ContinueButton.IsEnabled, Is.True);
				Assert.That (preferences.CanSearchByMeaning (true), Is.False);
				Assert.That (Index (null).Enabled, Is.False);

				dialog.OptIn.IsChecked = false;
				Click (dialog.ContinueButton);
				Assert.That (await result, Is.False);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task FailedSetupCanRetryAndEnableExistingAndFutureAccounts ()
		{
			var owner = new Window ();
			var mail = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var pop = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "user", "pop.example.org", 995);
			var legacy = mail with { Id = Guid.NewGuid () };
			var next = mail with { Id = Guid.NewGuid () };
			int attempts = 0;

			feature = feature with { InstallAsync = (settings, _, _) => {
				settings.PrepareSemanticModelDownload ();
				if (++attempts == 1)
					throw new IOException ("Offline");

				File.WriteAllText (model, "test");
				return Task.CompletedTask;
			} };

			try {
				owner.Show ();
				Index (legacy.Id).Storage = SemanticStorage.Summaries;
				var result = feature.ShowAsync (owner, preferences, [mail, pop, legacy]);
				var dialog = owner.OwnedWindows.OfType<WelcomeWindow> ().Single ();

				dialog.OptIn.IsChecked = true;
				Click (dialog.ContinueButton);
				Assert.That (dialog.Feedback.Text, Does.Contain ("Offline"));
				Assert.That (dialog.IsVisible, Is.True);
				Assert.That (preferences.CanSearchByMeaning (true), Is.False);
				Assert.That (preferences.IndexNewAccounts, Is.False);
				Assert.That (Index (mail.Id).Enabled, Is.False);

				Click (dialog.ContinueButton);
				Assert.That (await result, Is.True);
				Assert.That (preferences.CanSearchByMeaning (true), Is.True);
				Assert.That (preferences.IndexNewAccounts, Is.True);
				Assert.That (Index (mail.Id).Storage, Is.EqualTo (SemanticStorage.Passages));
				Assert.That (Index (null).Storage, Is.EqualTo (SemanticStorage.Passages));
				Assert.That (Index (pop.Id).Enabled, Is.False);
				Assert.That (Index (legacy.Id).Storage, Is.EqualTo (SemanticStorage.Summaries));

				Index (mail.Id).Storage = SemanticStorage.Memory;
				Index (null).Storage = SemanticStorage.Memory;
				Assert.That (feature.AccountAdded! (preferences, next), Is.True);
				Assert.That (Index (next.Id).Storage, Is.EqualTo (SemanticStorage.Passages));
				Assert.That (Index (mail.Id).Enabled, Is.False);
				Assert.That (feature.AccountAdded (preferences, pop), Is.False);
				Assert.That (Index (null).Enabled, Is.False);

				preferences.SetSearchByMeaning (false);
				Assert.That (feature.AccountAdded (preferences, mail), Is.False);
				preferences.SetSearchByMeaning (true);
				preferences.IndexNewAccounts = false;
				Assert.That (feature.AccountAdded (preferences, mail), Is.False);
				Assert.That (Index (mail.Id).Enabled, Is.False);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public void ExistingModelAndExplicitOptOutEachSuppressTheOffer ()
		{
			var owner = new Window ();

			try {
				owner.Show ();
				File.WriteAllText (model, "legacy");
				Assert.That (feature.ShowAsync (owner, preferences, []).IsCompletedSuccessfully, Is.True);
				File.Delete (model);
				preferences.SetSearchByMeaning (false);
				Assert.That (feature.ShowAsync (owner, preferences, []).IsCompletedSuccessfully, Is.True);
				Assert.That (owner.OwnedWindows, Is.Empty);
			} finally {
				owner.Close ();
			}
		}
	}
}
