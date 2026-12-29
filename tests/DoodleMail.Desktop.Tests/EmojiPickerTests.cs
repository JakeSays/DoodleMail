// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using SkiaSharp;

namespace DoodleMail.Desktop.Tests {
	public class EmojiPickerTests
	{
		// 290 is the inner width of the pane, which has seven columns.
		const int PickerWidth = 290;
		const int Columns = 7;

		static readonly string folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Emoji");
		static readonly EmojiEntry[] catalog = EmojiEntry.LoadCatalog (folder, glyph => glyph == "👍" ? "thumbsup" : null);

		readonly List<string> chosen = [];
		Window window = null!;
		EmojiPicker picker = null!;
		TextBox search = null!;
		TextBlock heading = null!;
		ListBox categories = null!;
		ListBox results = null!;

		[SetUp]
		public void SetUp ()
		{
			Dispatcher.UIThread.Invoke (() => {
				EmojiPainter.Load (folder);
				chosen.Clear ();
				picker = new EmojiPicker ();
				picker.EmojiChosen += (_, entry) => chosen.Add (entry.Glyph);
				window = new Window { Width = PickerWidth, Height = 500, Content = picker };
				window.Show ();
				picker.SetCatalog (catalog);
				search = picker.FindControl<TextBox> ("Search")!;
				heading = picker.FindControl<TextBlock> ("Heading")!;
				categories = picker.FindControl<ListBox> ("Categories")!;
				results = picker.FindControl<ListBox> ("Results")!;
				picker.FocusSearch ();
				Dispatcher.UIThread.RunJobs ();
			});
		}

		[TearDown]
		public void TearDown ()
		{
			Dispatcher.UIThread.Invoke (() => window.Close ());
		}

		void Press (PhysicalKey key)
		{
			window.KeyPressQwerty (key, RawInputModifiers.None);
			window.KeyReleaseQwerty (key, RawInputModifiers.None);
			Dispatcher.UIThread.RunJobs ();
		}

		void Type (string text)
		{
			window.KeyTextInput (text);
			Dispatcher.UIThread.RunJobs ();
		}

		void Click (Control control, MouseButton button = MouseButton.Left)
		{
			var point = control.TranslatePoint (new Point (control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

			window.MouseDown (point, button);
			window.MouseUp (point, button);
			Dispatcher.UIThread.RunJobs ();
		}

		EmojiEntry? Focused => (window.FocusManager?.GetFocusedElement () as ListBoxItem)?.DataContext as EmojiEntry;

		EmojiEntry[] Shown => results.ItemsSource!.Cast<EmojiEntry> ().ToArray ();

		[AvaloniaTest]
		public void CategoriesFollowTheCatalog ()
		{
			Assert.That (catalog, Has.Length.GreaterThan (3900));
			Assert.That (categories.ItemCount, Is.EqualTo (10));
			Assert.That (heading.Text, Is.EqualTo ("Smileys & Emotion"));
			Assert.That (Shown[0].Glyph, Is.EqualTo ("😀"));

			Click (categories.ContainerFromIndex (3)!);
			Assert.That (heading.Text, Is.EqualTo ("Animals & Nature"));
			Assert.That (Shown, Has.All.Matches<EmojiEntry> (entry => entry.Group == "Animals & Nature"));
			Assert.That (Shown, Has.Length.EqualTo (catalog.Count (entry => entry.Group == "Animals & Nature")));
		}

		[AvaloniaTest]
		public void SearchHasTheFocusWhenThePickerAppears ()
		{
			var hidden = new EmojiPicker ();
			var pane = new Border { IsVisible = false, Child = hidden };

			window.Content = pane;
			Dispatcher.UIThread.RunJobs ();
			hidden.SetCatalog (catalog);
			pane.IsVisible = true;
			hidden.FocusSearch ();

			Assert.That (hidden.FindControl<TextBox> ("Search")!.IsFocused, Is.True);
		}

		[AvaloniaTest]
		public void SearchCoversAllCategories ()
		{
			Click (categories.ContainerFromIndex (3)!);
			picker.FocusSearch ();
			Type ("HAND dark wav");

			Assert.That (Shown.Select (entry => entry.Name), Is.EqualTo (new[] { "waving hand: medium-dark skin tone", "waving hand: dark skin tone" }));
			Assert.That (heading.Text, Is.EqualTo ("Search results (2)"));
			Assert.That (categories.SelectedItem, Is.Null);

			search.Text = "thumbsup";
			Dispatcher.UIThread.RunJobs ();
			Assert.That (Shown.Select (entry => entry.Glyph), Is.EqualTo (new[] { "👍" }));

			search.Text = "no such emoji";
			Dispatcher.UIThread.RunJobs ();
			Assert.That (Shown, Is.Empty);
			Assert.That (heading.Text, Is.EqualTo ("No emoji found"));

			// The category from before the search comes back.
			search.Text = " ";
			Dispatcher.UIThread.RunJobs ();
			Assert.That (heading.Text, Is.EqualTo ("Animals & Nature"));

			// A category ends the search, also the one from before it.
			search.Text = "dog";
			Dispatcher.UIThread.RunJobs ();
			Click (categories.ContainerFromIndex (3)!);
			Assert.That (search.Text, Is.Empty);
			Assert.That (heading.Text, Is.EqualTo ("Animals & Nature"));
		}

		[AvaloniaTest]
		public void EachClickChoosesTheEmoji ()
		{
			var second = results.ContainerFromIndex (1)!;

			Click (second);
			Click (second);
			Click (results.ContainerFromIndex (Columns)!);
			Click (second, MouseButton.Right);

			Assert.That (chosen, Is.EqualTo (new[] { Shown[1].Glyph, Shown[1].Glyph, Shown[Columns].Glyph }));

			// The user can still change their mind before they release the button.
			var point = second.TranslatePoint (new Point (10, 10), window)!.Value;

			window.MouseDown (point, MouseButton.Left);
			window.MouseMove (point + new Point (100, 0));
			window.MouseUp (point + new Point (100, 0), MouseButton.Left);
			Assert.That (chosen, Has.Count.EqualTo (3));
		}

		[AvaloniaTest]
		public void KeysMoveInTheGrid ()
		{
			var shown = Shown;

			Press (PhysicalKey.ArrowDown);
			Assert.That (Focused, Is.EqualTo (shown[0]));
			Press (PhysicalKey.ArrowLeft);
			Press (PhysicalKey.ArrowUp);
			Assert.That (Focused, Is.EqualTo (shown[0]));
			Press (PhysicalKey.ArrowRight);
			Press (PhysicalKey.ArrowDown);
			Assert.That (Focused, Is.EqualTo (shown[Columns + 1]));
			Press (PhysicalKey.Enter);
			Press (PhysicalKey.Space);
			Assert.That (chosen, Is.EqualTo (new[] { shown[Columns + 1].Glyph, shown[Columns + 1].Glyph }));

			Press (PhysicalKey.End);
			Assert.That (Focused, Is.EqualTo (shown[^1]));
			Press (PhysicalKey.ArrowRight);
			Press (PhysicalKey.ArrowDown);
			Assert.That (Focused, Is.EqualTo (shown[^1]));
			Press (PhysicalKey.Home);
			Assert.That (Focused, Is.EqualTo (shown[0]));

			// Every step reaches the next row, also beyond the visible part.
			for (int row = 1; row < 15; row++) {
				Press (PhysicalKey.ArrowDown);
				Assert.That (Focused, Is.EqualTo (shown[row * Columns]));
			}
		}

		[AvaloniaTest]
		public void OnlyVisibleCellsExist ()
		{
			Click (categories.ContainerFromIndex (1)!);

			var shown = Shown;
			var scroll = results.GetVisualDescendants ().OfType<ScrollViewer> ().First ();

			Assert.That (shown, Has.Length.GreaterThan (2000));
			Assert.That (scroll.Extent.Height, Is.EqualTo ((shown.Length + Columns - 1) / Columns * 41));

			foreach (double part in new[] { 0, 0.3, 0.31, 1, 0.5, 0 }) {
				scroll.Offset = new Vector (0, part * (scroll.Extent.Height - scroll.Viewport.Height));
				Dispatcher.UIThread.RunJobs ();

				var cells = results.GetRealizedContainers ().ToArray ();
				var visible = cells.Where (cell => cell.TranslatePoint (new Point (1, 20), scroll) is { } point && point.Y > 0 && point.Y < scroll.Viewport.Height).ToArray ();

				Assert.That (cells, Has.Length.LessThan (120));
				Assert.That (visible, Has.Length.GreaterThanOrEqualTo ((int) (scroll.Viewport.Height / 41) * Columns));

				// Reused cells display their new emoji.
				foreach (var cell in cells) {
					var entry = shown[results.IndexFromContainer (cell)];

					Assert.That (cell.GetVisualDescendants ().OfType<EmojiImage> ().Single ().Glyph, Is.EqualTo (entry.Glyph));
					Assert.That (AutomationProperties.GetName (cell), Is.EqualTo (entry.Name));
					Assert.That (ToolTip.GetTip (cell), Is.EqualTo (entry.Name));
				}
			}

			// A new category starts at the top.
			scroll.Offset = new Vector (0, 9000);
			Dispatcher.UIThread.RunJobs ();
			Click (categories.ContainerFromIndex (0)!);
			Assert.That (scroll.Offset.Y, Is.Zero);
			Assert.That (results.ContainerFromIndex (0), Is.Not.Null);
		}

		[AvaloniaTest]
		public void FocusedCellSurvivesScrolling ()
		{
			var shown = Shown;
			var scroll = results.GetVisualDescendants ().OfType<ScrollViewer> ().First ();

			Press (PhysicalKey.ArrowDown);
			Press (PhysicalKey.ArrowRight);
			scroll.Offset = new Vector (0, 700);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (Focused, Is.EqualTo (shown[1]));
			Press (PhysicalKey.ArrowRight);
			Assert.That (Focused, Is.EqualTo (shown[2]));
			Assert.That (scroll.Offset.Y, Is.Zero);
		}

		[AvaloniaTest]
		public void FontContainsNearlyAllEmoji ()
		{
			var painter = EmojiPainter.Load (folder);
			var missing = new List<string> ();

			foreach (var entry in catalog) {
				using var picture = painter.Paint (entry.Glyph, 16);

				// Even the smallest emoji covers a few pixels, and none fills the whole square.
				if (picture == null)
					missing.Add (entry.Glyph);
				else
					Assert.That (picture.Pixels.Count (pixel => pixel.Alpha > 0), Is.InRange (10, 250), entry.Name);
			}

			Assert.That (missing, Is.EqualTo (new[] { "👪" }));
		}

		[AvaloniaTest]
		public void EmojiHaveTheirColors ()
		{
			var painter = EmojiPainter.Load (folder);

			Assert.That (Color (painter, "🟩", 0.5, 0.5), Is.EqualTo ("green"));
			Assert.That (Color (painter, "🔴", 0.5, 0.5), Is.EqualTo ("red"));
			Assert.That (Color (painter, "🔵", 0.5, 0.5), Is.EqualTo ("blue"));

			// The left third of the Italian flag is green and the right one is red, so the picture is neither turned nor mirrored.
			Assert.That (Color (painter, "🇮🇹", 0.2, 0.5), Is.EqualTo ("green"));
			Assert.That (Color (painter, "🇮🇹", 0.8, 0.5), Is.EqualTo ("red"));
			Assert.That (Color (painter, "🇩🇪", 0.5, 0.74), Is.EqualTo ("red green"));
			Assert.That (Color (painter, "🔴", 0.02, 0.02), Is.EqualTo ("transparent"));
		}

		static string Color (EmojiPainter painter, string emoji, double x, double y)
		{
			const int size = 64;
			using var picture = painter.Paint (emoji, size)!;
			SKColor color = picture.GetPixel ((int) (x * size), (int) (y * size));

			if (color.Alpha == 0)
				return "transparent";

			return string.Join (' ', new[] { color.Red > 150 ? "red" : "", color.Green > 130 ? "green" : "", color.Blue > 170 ? "blue" : "" }.Where (name => name.Length > 0));
		}
	}
}
