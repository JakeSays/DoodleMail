// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using HyperText.Painting.Printing;
using NUnit.Framework;
using Texts = DoodleMail.Desktop.Localization.Printing;

namespace DoodleMail.Desktop.Tests {
	public class PrintWindowTests
	{
		/// <summary>
		/// Stands for the printer of the system, including its dialog.
		/// </summary>
		sealed class TestPrinter : SystemPrinter
		{
			internal string[] Queues { get; init; } = [];
			internal PaperSetup? Paper { get; init; }
			internal Exception? Error { get; init; }
			internal bool IsCanceled { get; init; }
			internal PrintRequest? Request { get; private set; }
			internal PaginatedDocument? Pages { get; private set; }
			internal bool IsDisposed { get; private set; }

			internal override IReadOnlyList<string> Names {
				get { return Queues; }
			}

			internal override async Task<bool> PrintAsync (Window owner, PrintRequest request, CancellationToken cancellationToken)
			{
				Request = request;

				if (Error != null)
					throw Error;

				if (IsCanceled)
					return false;

				Pages = await request.LayOut (Paper, cancellationToken);
				return true;
			}

			public override void Dispose ()
			{
				IsDisposed = true;
			}
		}

		static PrintJob Job (string html, bool hasSelection = false)
		{
			var message = new PrintableDocument (html);

			return new PrintJob ("Subject", PrintJob.CreateHeader ("Subject", [("To", "me@example.test")]), hasSelection, (options, token) => PaginatedDocument.Create (message, options, token));
		}

		static async Task<PrintWindow> ShowAsync (PrintJob job, SystemPrinter? printer)
		{
			var window = new PrintWindow ("Print", job, () => Task.FromResult (printer));

			window.Show ();
			await WaitAsync (() => window.SaveButton.IsEnabled);
			return window;
		}

		static async Task WaitAsync (Func<bool> condition)
		{
			for (int i = 0; i < 300 && !condition (); i++)
				await Task.Delay (10);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (condition (), Is.True, "The window did not finish in time.");
		}

		static void Click (Button button)
		{
			button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent, button));
			Dispatcher.UIThread.RunJobs ();
		}

		static bool IsDark (byte red, byte green, byte blue)
		{
			return red < 100 && green < 100 && blue < 100;
		}

		[AvaloniaTest]
		public async Task SystemDialogDecidesAboutThePaper ()
		{
			var printer = new TestPrinter { Paper = new PaperSetup (500, 400, 20) };
			var window = await ShowAsync (Job ("<p>Text</p>"), printer);
			bool closed = false;

			window.Closed += (_, _) => closed = true;
			Assert.That (window.PrinterOptions.IsVisible || window.SelectionBox.IsVisible, Is.False);
			Assert.That (window.PrintButton.Content, Is.EqualTo (Texts.PrintWithDialog));
			Assert.That (window.Status.Text, Is.Empty);

			window.PaperList.SelectedIndex = PaperNames.IndexOf (PaperSize.A5);
			window.OrientationList.SelectedIndex = 1;
			await WaitAsync (() => window.SaveButton.IsEnabled && window.Preview.Document!.PageSizes[0].Width > 700);
			Assert.That (window.Preview.Document!.PageSizes.Single ().Width, Is.EqualTo (PaperSize.A5.Height).Within (0.1));
			Assert.That (window.Preview.Document.PageSizes.Single ().Height, Is.EqualTo (PaperSize.A5.Width).Within (0.1));

			Click (window.PrintButton);
			await WaitAsync (() => closed);
			Assert.That (printer.Request!.Title, Is.EqualTo ("Subject"));
			Assert.That (printer.Request.Options.IsLandscape, Is.True);
			Assert.That (printer.Request.Options.PaperSize, Is.SameAs (PaperSize.A5));
			Assert.That (printer.Request.Printer, Is.Null);
			Assert.That (printer.Pages!.PageSizes.Single (), Is.EqualTo (new System.Drawing.SizeF (500, 400)));
			Assert.That (printer.IsDisposed, Is.True);
		}

		[AvaloniaTest]
		public async Task PrintersOfCupsAreChosenInTheWindow ()
		{
			var printer = new TestPrinter { Queues = ["Office", "Home"] };
			var window = await ShowAsync (Job ("<p>Text</p>"), printer);
			bool closed = false;

			window.Closed += (_, _) => closed = true;
			Assert.That (window.PrinterOptions.IsVisible, Is.True);
			Assert.That (window.PrintButton.Content, Is.EqualTo (Texts.Print));
			Assert.That (window.PrinterList.SelectedItem, Is.EqualTo ("Office"));
			window.PrinterList.SelectedIndex = 1;
			window.CopyCount.Value = 3;

			var preview = window.Preview.Document;

			Click (window.PrintButton);
			await WaitAsync (() => closed);
			Assert.That (printer.Request!.Printer, Is.EqualTo ("Home"));
			Assert.That (printer.Request.Copies, Is.EqualTo (3));
			Assert.That (printer.Pages, Is.SameAs (preview));
		}

		[AvaloniaTest]
		public async Task WindowStaysOpenAfterCancellationAndErrors ()
		{
			foreach (var printer in new[] { new TestPrinter { IsCanceled = true }, new TestPrinter { Error = new IOException ("offline") } }) {
				var window = await ShowAsync (Job ("<p>Text</p>"), printer);

				Click (window.PrintButton);
				Assert.That (window.IsVisible, Is.True);
				Assert.That (window.Status.Text, Is.EqualTo (printer.IsCanceled ? string.Empty : "Cannot print: offline"));
				Assert.That (window.PrintButton.IsEnabled && window.SaveButton.IsEnabled && window.Options.IsEnabled, Is.True);
				Assert.That (printer.IsDisposed, Is.False);
				window.Close ();
				Assert.That (printer.IsDisposed, Is.True);
			}
		}

		[AvaloniaTest]
		public async Task PdfFileDoesNotNeedAPrinter ()
		{
			var folder = Directory.CreateTempSubdirectory ("doodlemail-print-");
			var window = await ShowAsync (Job ("<p>Text</p>"), null);

			try {
				var path = Path.Combine (folder.FullName, "message.pdf");

				Assert.That (window.PrintButton.IsEnabled, Is.False);
				Assert.That (window.Status.Text, Is.EqualTo (Texts.NoPrinter));
				File.WriteAllText (path, "old");
				PrintWindow.SavePdf (window.Preview.Document!, "Subject", path);
				Assert.That (File.ReadAllBytes (path).AsSpan (0, 5).SequenceEqual ("%PDF-"u8), Is.True);
				Assert.That (folder.GetFiles (), Has.Length.EqualTo (1));
			} finally {
				window.Close ();
				folder.Delete (true);
			}
		}

		[AvaloniaTest]
		public async Task OptionsChangeThePreview ()
		{
			var options = new List<PrintOptions> ();
			var job = Job ("<p>Text</p>", hasSelection: true);
			var paginate = job.Paginate;

			job = job with {
				Paginate = (option, token) => {
					options.Add (option);
					return paginate (option, token);
				}
			};

			var window = await ShowAsync (job, new TestPrinter ());

			Assert.That (options, Has.Count.EqualTo (1));
			Assert.That (options[0].Header, Is.EqualTo (job.Header));
			Assert.That (options[0].Margins, Is.Null);
			Assert.That (options[0].PrintBackgrounds || options[0].ShowPageNumbers || options[0].SelectionOnly || options[0].IsLandscape, Is.False);
			Assert.That (window.SelectionBox.IsVisible, Is.True);

			window.HeaderBox.IsChecked = false;
			window.BackgroundBox.IsChecked = true;
			window.NumberBox.IsChecked = true;
			window.SelectionBox.IsChecked = true;
			window.MarginList.SelectedIndex = 1;
			window.ScalePercent.Value = 150;
			await WaitAsync (() => window.SaveButton.IsEnabled);

			Assert.That (options[^1].Header, Is.Null);
			Assert.That (options[^1].PrintBackgrounds && options[^1].ShowPageNumbers && options[^1].SelectionOnly, Is.True);
			Assert.That (options[^1].Margins, Is.Not.Null.And.Property ("Top").EqualTo (96).And.Property ("Right").EqualTo (96).And.Property ("Bottom").EqualTo (96).And.Property ("Left").EqualTo (96));
			Assert.That (options[^1].Scale, Is.EqualTo (1.5));
			Assert.That (window.PageNumber.Text, Is.EqualTo ("Page 1 of 1"));
			window.Close ();
		}

		[AvaloniaTest]
		public async Task PlainTextOfTheDarkThemeIsDarkOnPaper ()
		{
			var typography = Preferences.User.Typography;
			var body = new MessageBodyView ("<p>Text</p>", true, new MessagePictures (EmbeddedPictures.None, _ => false), typography);
			var window = new Window { Width = 400, Height = 300, Content = body };

			window.Show ();
			body.ApplyAppearance (true, Color.FromRgb (0x29, 0x29, 0x29), 1);
			await body.LoadAsync ();

			var pages = await body.Viewer.Paginate (new PrintOptions { PrintBackgrounds = true });
			var dark = PrintedPixels.CountByRow (pages, 0, IsDark);

			// Only the letters are dark, not the paper.
			Assert.That (dark.Max (), Is.InRange (3, 40));
			window.Close ();
		}

		[AvaloniaTest]
		public async Task DraftPrintsItsOwnPicturesInTheWidthOfThePaper ()
		{
			using var bitmap = new SkiaSharp.SKBitmap (3000, 300);

			bitmap.Erase (SkiaSharp.SKColors.Red);

			using var data = bitmap.Encode (SkiaSharp.SKEncodedImageFormat.Png, 100);
			var picture = new ComposerPicture (Guid.NewGuid (), "png", data.ToArray (), "photo.png");
			var editor = new HtmlEditor ();
			var window = new Window { Width = 600, Height = 400, Content = editor };

			window.Show ();

			try {
				editor.SetHtml ($"<p>Text</p><img src=\"cid:{picture.ContentId}\"><img src=\"cid:none@example.test\"><img src=\"https://a.example.test/one.png\">", [picture]);

				var pages = await editor.PaginateAsync (new PrintOptions { PaperSize = PaperSize.Letter, Margins = new PageMargins (58) }, CancellationToken.None);
				var red = PrintedPixels.CountByRow (pages, 0, (r, g, b) => r > 200 && g < 50 && b < 50).Where (count => count > 600).ToArray ();

				// The body has a margin of 8 pixels, so 684 are left for the picture.
				Assert.That (red.Max (), Is.InRange (680, 700));
				Assert.That (red, Has.Length.InRange (66, 71));
			} finally {
				editor.Close ();
				window.Close ();
			}
		}

		[Test]
		public void HeaderContainsPlainText ()
		{
			var html = PrintJob.CreateHeader ("<b>Offer</b> & more", [("From", "\"Ada\" <ada@example.test>"), ("Cc", "")]);

			Assert.That (html, Does.EndWith ("<h1>&lt;b&gt;Offer&lt;/b&gt; &amp; more</h1><div><b>From:</b> &quot;Ada&quot; &lt;ada@example.test&gt;</div>"));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void PortalKeepsThePaper (bool landscape)
		{
			var setup = PortalPrinter.CreatePageSetup (new PrintOptions { PaperSize = PaperSize.A4, IsLandscape = landscape });
			var paper = PortalPrinter.ReadPaper (setup)!;

			// The size is that of the upright sheet, and the orientation turns it.
			Assert.That (setup["Name"].GetString (), Is.EqualTo ("iso_a4_210x297mm"));
			Assert.That (setup["Width"].GetDouble (), Is.EqualTo (210).Within (0.01));
			Assert.That (paper.Width, Is.EqualTo (landscape ? PaperSize.A4.Height : PaperSize.A4.Width).Within (0.01));
			Assert.That (paper.Height, Is.EqualTo (landscape ? PaperSize.A4.Width : PaperSize.A4.Height).Within (0.01));
			Assert.That (PortalPrinter.ReadPaper ([]), Is.Null);
		}

		[Test]
		public void CupsGetsThePaperAndTheCopies ()
		{
			Assert.That (CupsPrinter.CreateOptions (new PrintOptions { PaperSize = PaperSize.Letter }, 2), Is.EqualTo (new[] { ("media", "na_letter_8.5x11in"), ("copies", "2") }));
			Assert.That (CupsPrinter.CreateOptions (new PrintOptions { PaperSize = PaperSize.FromMillimeters (100, 150) }, 1)[0].Value, Is.EqualTo ("custom_100x150mm_100x150mm"));
		}

		[Test]
		public void PageRangesOnlyContainExistingPages ()
		{
			Assert.That (WindowsPrinter.SelectPages (4, []), Is.EqualTo (new[] { 0, 1, 2, 3 }));
			Assert.That (WindowsPrinter.SelectPages (4, [(3, 9), (1, 1)]), Is.EqualTo (new[] { 2, 3, 0 }));
			Assert.That (WindowsPrinter.SelectPages (2, [(5, 6)]), Is.Empty);
		}

		[Test]
		public void WhiteEdgesAreNotSentToThePrinter ()
		{
			const int rowBytes = 10 * 4;
			var pixels = new byte[6 * rowBytes];

			pixels.AsSpan ().Fill (0xFF);
			Assert.That (WindowsPrinter.FindUsedArea (pixels, rowBytes), Is.EqualTo (default (System.Drawing.Rectangle)));

			// The green part of the pixel in row 1 and column 7, and the red part of the one in row 4 and column 3
			pixels[1 * rowBytes + 7 * 4 + 1] = 0;
			pixels[4 * rowBytes + 3 * 4 + 2] = 100;
			Assert.That (WindowsPrinter.FindUsedArea (pixels, rowBytes), Is.EqualTo (new System.Drawing.Rectangle (3, 1, 5, 4)));
		}
	}
}
