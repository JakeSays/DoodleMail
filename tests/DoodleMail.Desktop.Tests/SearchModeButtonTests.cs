// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoodleMail.Storage;
using NUnit.Framework;

[assembly: AvaloniaTestApplication (typeof (DoodleMail.Desktop.Tests.SearchTestApp))]

namespace DoodleMail.Desktop.Tests {
	/// <summary>
	/// Loads the desktop resources without opening an account, settings file or native reader.
	/// </summary>
	public sealed class SearchTestApp : App
	{
		/// <summary>
		/// Creates an isolated desktop for keyboard and rendering tests.
		/// </summary>
		public static AppBuilder BuildAvaloniaApp () => AppBuilder.Configure<SearchTestApp> ().UseHeadless (new AvaloniaHeadlessPlatformOptions ());

		/// <summary>
		/// Initializes just the palette used by search controls.
		/// </summary>
		public override void OnFrameworkInitializationCompleted ()
		{
			ApplyAccent (AccentColorChoice.Blue);
		}
	}

	public class SearchModeButtonTests
	{
		/// <summary>
		/// Search progress changes the empty pane without displacing content selected mid-search.
		/// </summary>
		[AvaloniaTest]
		public void SearchPromptNeverReplacesReaderContent ()
		{
			var reader = new MessageReaderView ();

			reader.ShowEmpty ();
			Assert.That (reader.StumpedDoodle.IsVisible, Is.True);
			reader.SetEmptyPrompt (ReaderPrompt.Searching);
			Assert.That (reader.SearchingDoodle.IsVisible, Is.True);
			Assert.That (reader.StumpedDoodle.IsVisible, Is.False);

			reader.ShowNotice ("Loading a selected message");
			reader.SetEmptyPrompt (ReaderPrompt.NoMatches);
			Assert.That (reader.EmptyState.IsVisible, Is.False);
			Assert.That (reader.Notice.Text, Is.EqualTo ("Loading a selected message"));

			reader.ShowEmpty ();
			Assert.That (reader.EmptyPrompt.Text, Is.EqualTo (Localization.Shell.NoMatches));
			Assert.That (reader.StumpedDoodle.IsVisible, Is.True);
			Assert.That (reader.SearchingDoodle.IsVisible, Is.False);
			reader.SetEmptyPrompt (ReaderPrompt.SelectMessage);
			Assert.That (reader.EmptyPrompt.Text, Is.EqualTo (Localization.Reader.SelectAMessageToRead));
		}

		/// <summary>
		/// Reopening explicit ranking keeps the operator editor and does not offer a keyword retry.
		/// </summary>
		[AvaloniaTest]
		public void ExplicitRankingUsesStructuredInputUntilTheOperatorIsRemoved ()
		{
			var button = new SearchModeButton ();
			var editor = new TextBox ();
			var session = new SearchModeSession (editor, button, null);
			const string text = "from:amy semantic:travel";

			session.SetText (text, false);
			session.ShowResults (text, session.Semantic);
			Assert.That (button.Label.Text, Is.EqualTo ("Semantic"));
			Assert.That (session.NaturalLanguage, Is.False);
			Assert.That (session.CanRecover, Is.False);
			editor.Text = "from:amy";
			session.Evaluate ();
			Assert.That (button.IsEnabled, Is.True);
			Assert.That (session.Semantic, Is.False);
		}

		[AvaloniaTest]
		public void AutomaticAndLockedModesInReducedMotion ()
		{
			var previous = Environment.GetEnvironmentVariable ("DOODLEMAIL_REDUCE_MOTION");
			var window = new Window ();

			try {
				Environment.SetEnvironmentVariable ("DOODLEMAIL_REDUCE_MOTION", "1");
				var button = new SearchModeButton ();
				var mode = new SearchInputMode ();
				var announcements = new List<string?> ();

				button.Announcement.PropertyChanged += (_, e) => {
					if (e.Property == TextBlock.TextProperty)
						announcements.Add (button.Announcement.Text);
				};
				window.Content = button;
				window.Show ();
				button.ShowMode (mode);
				Assert.That (button.Caption.MaxWidth, Is.Zero);
				Assert.That (button.Lens.Opacity, Is.EqualTo (1));
				Assert.That (button.Sparkle.Opacity, Is.Zero);

				mode.ByMeaning ("the email about my lease", SearchSyntax.Gmail, true);
				button.ShowMode (mode);
				Assert.That (button.Sparkle.Opacity, Is.EqualTo (1));
				Assert.That (button.Lens.Opacity, Is.Zero);
				Assert.That (button.Caption.MaxWidth, Is.Positive);
				Assert.That (button.Label.Text, Is.EqualTo ("Semantic"));
				Assert.That (button.LockGlyph.IsVisible, Is.False);
				button.ShowLoading (true);
				Assert.That (button.Label.Text, Is.EqualTo ("Fetching…"));
				Assert.That (button.Pulse.Opacity, Is.EqualTo (1));
				Assert.That (button.Sparkle.Transitions, Is.Null.Or.Empty);
				button.ShowLoading (false);
				Assert.That (button.Label.Text, Is.EqualTo ("Semantic"));

				mode.Override = true;
				button.ShowMode (mode);
				Assert.That (button.LockGlyph.IsVisible, Is.True);
				Assert.That (AutomationProperties.GetName (button), Does.Contain ("Semantic, set manually"));
				mode.Override = false;
				button.ShowMode (mode);
				Assert.That (button.Label.Text, Is.EqualTo ("Keyword"));
				Assert.That (button.Lens.Opacity, Is.EqualTo (1));
				Assert.That (button.LockGlyph.IsVisible, Is.True);
				Assert.That (announcements, Is.EqualTo (new[] { "Semantic search", "Keyword search" }));
			} finally {
				window.Close ();
				Environment.SetEnvironmentVariable ("DOODLEMAIL_REDUCE_MOTION", previous);
			}
		}

		[AvaloniaTest]
		public void KeyboardMenuExposesExpansionAndRestoresTheCaret ()
		{
			var button = new SearchModeButton ();
			var editor = new TextBox { Text = "invoice", ClearSelectionOnLostFocus = false };
			var window = new Window { Content = new StackPanel { Children = { button, editor } } };
			var session = new SearchModeSession (editor, button, null);
			var peer = (IExpandCollapseProvider) ControlAutomationPeer.CreatePeerForElement (button);

			try {
				session.Evaluate (refresh: true);
				window.Show ();
				editor.Focus ();
				editor.CaretIndex = 3;
				button.Focus ();

				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Assert.That (peer.ExpandCollapseState, Is.EqualTo (ExpandCollapseState.Expanded));
				window.KeyPressQwerty (PhysicalKey.ArrowDown, RawInputModifiers.None);
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Dispatcher.UIThread.RunJobs ();
				Assert.That (session.Semantic, Is.True);
				Assert.That (editor.IsFocused, Is.True);
				Assert.That (editor.CaretIndex, Is.EqualTo (3));
				Assert.That (peer.ExpandCollapseState, Is.EqualTo (ExpandCollapseState.Collapsed));
				peer.Expand ();
				window.KeyPressQwerty (PhysicalKey.Escape, RawInputModifiers.None);
				Assert.That (peer.ExpandCollapseState, Is.EqualTo (ExpandCollapseState.Collapsed));
				Assert.That (session.Semantic, Is.True);
			} finally {
				window.Close ();
			}
		}

		[AvaloniaTest]
		public async Task TypingWaitsButEnterAndRecoveryUseTheCurrentMode ()
		{
			var button = new SearchModeButton ();
			var editor = new TextBox ();
			var window = new Window { Content = new StackPanel { Children = { button, editor } } };
			var session = new SearchModeSession (editor, button, null);
			var detected = new TaskCompletionSource ();
			var submissions = new List<(string?, bool)> ();
			const string query = "the email about the lease renewal";

			try {
				window.Show ();
				editor.Focus ();
				session.Changed += () => detected.TrySetResult ();
				editor.AddHandler (InputElement.KeyDownEvent, (_, e) => {
					if (!session.HandleKey (e) && e.Key == Key.Enter)
						submissions.Add ((editor.Text, session.Semantic));
				}, RoutingStrategies.Tunnel);
				session.RetryRequested += () => submissions.Add ((editor.Text, session.Semantic));

				window.KeyTextInput (query);
				Assert.That (session.Semantic, Is.False);
				await detected.Task.WaitAsync (TimeSpan.FromSeconds (3));
				Assert.That (session.Semantic, Is.True);
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				session.ShowResults (query, true);
				Assert.That (session.CanRecover, Is.True);
				session.Retry ();
				Assert.That (button.LockGlyph.IsVisible, Is.True);
				Assert.That (submissions, Is.EqualTo (new[] { (query, true), (query, false) }));

				editor.Clear ();
				window.KeyTextInput (query);
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Assert.That (submissions.Last (), Is.EqualTo ((query, true)));
				editor.Text = "from:alice " + query;
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Assert.That (submissions.Last (), Is.EqualTo ((editor.Text, false)));

				editor.Text = "winter travel plans";
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				session.ShowResults (editor.Text, false);
				Assert.That (session.CanRecover, Is.True);
				session.Dismiss ();
				session.ShowResults (editor.Text, false);
				Assert.That (session.CanRecover, Is.False);
				window.KeyPressQwerty (PhysicalKey.S, (OperatingSystem.IsMacOS () ? RawInputModifiers.Meta : RawInputModifiers.Control) | RawInputModifiers.Shift);
				Assert.That (submissions.Last (), Is.EqualTo ((editor.Text, true)));
				Assert.That (submissions.Count, Is.EqualTo (6));
			} finally {
				window.Close ();
			}
		}

		[AvaloniaTest]
		public async Task PasteDetectsImmediatelyAndMenuChangesDoNotSubmitUnfinishedEdits ()
		{
			var button = new SearchModeButton ();
			var editor = new TextBox ();
			var window = new Window { Content = new StackPanel { Children = { button, editor } } };
			var session = new SearchModeSession (editor, button, new SearchDetectionOptions (DebounceMilliseconds: 5000));
			var retries = new List<string?> ();
			const string query = "the email from my landlord about the lease renewal";

			try {
				window.Show ();
				editor.Focus ();
				session.RetryRequested += () => retries.Add (editor.Text);
				await window.Clipboard!.SetTextAsync (query);
				editor.Paste ();
				Dispatcher.UIThread.RunJobs ();
				Assert.That (editor.Text, Is.EqualTo (query));
				Assert.That (session.Semantic, Is.True);

				session.ShowResults (query, true);
				editor.Text = "a different query";
				button.Keyword.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
				Assert.That (session.Semantic, Is.False);
				Assert.That (retries, Is.Empty);
				session.Retry ();
				Assert.That (retries, Is.EqualTo (new[] { query }));

				button.IsVisible = false;
				session.Evaluate (refresh: true);
				Assert.That (session.Semantic, Is.False);
				button.IsVisible = true;
				session.Evaluate (refresh: true);
				Assert.That (session.Semantic, Is.True);
			} finally {
				window.Close ();
			}
		}

		[AvaloniaTest]
		public void ChipUsesThemeTextAndPreservesItsHighContrastOutline ()
		{
			var button = new SearchModeButton ();
			var window = new Window { Content = button };
			var mode = new SearchInputMode { Override = true };

			try {
				button.Chip.Classes.Remove ("motion");
				window.Show ();
				button.ShowMode (mode);
				var opacity = button.Tint.Opacity;

				foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark }) {
					window.RequestedThemeVariant = theme;

					var text = ((ISolidColorBrush) button.Label.Foreground!).Color;
					var background = ((ISolidColorBrush) window.FindResource (theme, "ApplicationBackgroundBrush")!).Color;

					Assert.That (((ISolidColorBrush) button.Sparkle.Foreground!).Color, Is.EqualTo (text));
					foreach (var accent in Enum.GetValues<AccentColorChoice> ()) {
						window.Resources["Accent"] = ThemePalette.Swatch (accent);

						var tint = ((ISolidColorBrush) button.Tint.Background!).Color;
						var chip = Color.FromRgb ((byte) (background.R * (1 - opacity) + tint.R * opacity),
							(byte) (background.G * (1 - opacity) + tint.G * opacity), (byte) (background.B * (1 - opacity) + tint.B * opacity));
						var ratio = (Luminance (chip) + 0.05) / (Luminance (text) + 0.05);

						Assert.That (Math.Max (ratio, 1 / ratio), Is.GreaterThanOrEqualTo (4.5), $"{theme} / {accent}");
					}
				}

				window.Resources.MergedDictionaries.Add (App.HighContrastPalette ());
				Assert.That (((ISolidColorBrush) button.Outline.BorderBrush!).Color, Is.EqualTo (SystemTheme.WindowTextColor));
			} finally {
				window.Close ();
			}
		}

		static double Luminance (Color color) => 0.2126 * Linear (color.R) + 0.7152 * Linear (color.G) + 0.0722 * Linear (color.B);

		static double Linear (byte component)
		{
			double value = component / 255.0;

			return value <= 0.04045 ? value / 12.92 : Math.Pow ((value + 0.055) / 1.055, 2.4);
		}
	}
}
