// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HyperText.Painting.Loading;
using HyperText.Painting.Printing;
using HyperText.Ui.Avalonia.Printing;
using Texts = DoodleMail.Desktop.Localization.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews the pages of a message or draft, prints them, and saves them as a PDF file.
	/// </summary>
	/// <remarks>
	/// Every change of an option lays out the pages again in the background. The window stays open after an error, so the user can try
	/// another printer or save a file instead.
	/// </remarks>
	internal sealed partial class PrintWindow : Window
	{
		const int WholePage = 0, PageWidth = 1;
		const int WideMargins = 1, NoMargins = 2;
		const double Percent = 100;

		static readonly double[] zoomFactors = [0.5, 0.75, 1, 1.5, 2, 3];
		static readonly PageMargins wideMargins = new PageMargins (PaperSetup.UnitsPerInch);

		readonly PrintJob job;
		readonly Func<Task<SystemPrinter?>> findPrinter;
		CancellationTokenSource? preparing, printing;
		SystemPrinter? printer;
		bool searched, closed;

		/// <summary>
		/// Creates the window for a message.
		/// </summary>
		/// <param name="title">The title of the window.</param>
		/// <param name="job">The message or draft.</param>
		/// <param name="findPrinter">Finds the printer of the system, or null for the usual one. The window disposes the result.</param>
		internal PrintWindow (string title, PrintJob job, Func<Task<SystemPrinter?>>? findPrinter = null)
		{
			InitializeComponent ();

			this.job = job;
			this.findPrinter = findPrinter ?? SystemPrinter.FindAsync;
			Title = title;
			PaperList.ItemsSource = PaperNames.All.Select (paper => paper.Label).ToArray ();
			PaperList.SelectedIndex = PaperNames.IndexOf (PaperSize.Default);
			ZoomList.ItemsSource = new[] { Texts.WholePage, Texts.PageWidth }.Concat (zoomFactors.Select (factor => factor.ToString ("P0"))).ToArray ();
			ZoomList.SelectedIndex = PageWidth;
			SelectionBox.IsVisible = job.HasSelection;

			foreach (var list in new[] { PaperList, OrientationList, MarginList })
				list.SelectionChanged += (_, _) => UpdatePreview ();

			foreach (var box in new[] { HeaderBox, BackgroundBox, NumberBox, SelectionBox })
				box.IsCheckedChanged += (_, _) => UpdatePreview ();

			ScalePercent.ValueChanged += (_, _) => UpdatePreview ();
			ZoomList.SelectionChanged += (_, _) => UpdateZoom ();
			Scroller.SizeChanged += (_, _) => UpdateZoom ();
			Preview.PropertyChanged += (_, e) => {
				if (e.Property == PrintPreview.CurrentPageProperty)
					UpdatePageNumber ();
			};
		}

		/// <summary>
		/// Starts the layout of the pages and the search for a printer.
		/// </summary>
		/// <param name="e">Not used.</param>
		protected override void OnOpened (EventArgs e)
		{
			base.OnOpened (e);
			UpdatePreview ();
			FindPrinter ();
		}

		/// <summary>
		/// Cancels all work that has not reached the printer.
		/// </summary>
		/// <param name="e">Not used.</param>
		protected override void OnClosed (EventArgs e)
		{
			closed = true;
			preparing?.Cancel ();
			printing?.Cancel ();

			// While it is printing, the printer still needs its connection.
			if (printing == null)
				printer?.Dispose ();

			base.OnClosed (e);
		}

		async void FindPrinter ()
		{
			var found = await findPrinter ();

			if (closed) {
				found?.Dispose ();
				return;
			}

			printer = found;
			searched = true;

			if (printer is { Names.Count: > 0 }) {
				PrinterOptions.IsVisible = true;
				PrinterList.ItemsSource = printer.Names;
				PrinterList.SelectedIndex = 0;
				PrintButton.Content = Texts.Print;
			}

			UpdateStatus ();
			UpdateButtons ();
		}

		PrintOptions CreateOptions (PaperSetup? paper)
		{
			var size = PaperNames.All[PaperList.SelectedIndex].Size;

			return new PrintOptions {
				PaperSize = paper == null ? size : new PaperSize (paper.Width, paper.Height),
				IsLandscape = paper == null && OrientationList.SelectedIndex == 1,
				Margins = MarginList.SelectedIndex switch {
					WideMargins => wideMargins,
					NoMargins => new PageMargins (0),
					_ => null
				},
				UnprintableMargin = paper?.UnprintableMargin ?? 0,
				Scale = (double) (ScalePercent.Value ?? 100) / Percent,
				PrintBackgrounds = BackgroundBox.IsChecked == true,
				ShowPageNumbers = NumberBox.IsChecked == true,
				SelectionOnly = SelectionBox.IsChecked == true,
				Header = HeaderBox.IsChecked == true ? job.Header : null
			};
		}

		async void UpdatePreview ()
		{
			using var stop = new CancellationTokenSource ();

			preparing?.Cancel ();
			preparing = stop;
			Status.Text = Texts.PreparingPages;
			UpdateButtons ();

			var pages = await job.Paginate (CreateOptions (null), stop.Token);

			if (preparing != stop)
				return;

			preparing = null;

			if (closed)
				return;

			Preview.Document = pages;
			UpdateStatus ();
			UpdateZoom ();
			UpdatePageNumber ();
			UpdateButtons ();
		}

		void UpdateStatus ()
		{
			if (Preview.Document is not { } pages || preparing != null)
				return;

			if (pages.PageSizes.IsEmpty)
				Status.Text = Texts.NothingToPrint;
			else if (pages.Outcome != LoadOutcome.Complete)
				Status.Text = Texts.Incomplete;
			else
				Status.Text = searched && printer == null ? Texts.NoPrinter : string.Empty;
		}

		void UpdateButtons ()
		{
			bool ready = preparing == null && printing == null && Preview.Document is { PageSizes.IsEmpty: false };

			PrintButton.IsEnabled = ready && printer != null;
			SaveButton.IsEnabled = ready;
			Options.IsEnabled = printing == null;
		}

		void UpdateZoom ()
		{
			Preview.Zoom = ZoomList.SelectedIndex switch {
				WholePage => Preview.FindFittingZoom (Scroller.Bounds.Size, true),
				PageWidth => Preview.FindFittingZoom (Scroller.Bounds.Size, false),
				_ => zoomFactors[ZoomList.SelectedIndex - PageWidth - 1]
			};
		}

		void UpdatePageNumber ()
		{
			PageNumber.Text = Preview.Document is { PageSizes.IsEmpty: false } pages ? string.Format (Texts.PageOf, Preview.CurrentPage + 1, pages.PageSizes.Length) : string.Empty;
		}

		async void OnPrint (object? sender, RoutedEventArgs e)
		{
			if (printer == null || printing != null)
				return;

			using var stop = printing = new CancellationTokenSource ();
			var request = new PrintRequest (job.Title, CreateOptions (null), LayOutAsync, PrinterList.SelectedItem as string, (int) (CopyCount.Value ?? 1));
			bool printed = false;

			UpdateButtons ();

			try {
				printed = await printer.PrintAsync (this, request, stop.Token);
				UpdateStatus ();
			} catch (OperationCanceledException) {
				UpdateStatus ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = string.Format (Texts.CannotPrint, ex.Message);
			} finally {
				printing = null;

				if (closed)
					printer.Dispose ();
			}

			if (closed)
				return;

			if (printed)
				Close ();
			else
				UpdateButtons ();
		}

		async Task<PaginatedDocument> LayOutAsync (PaperSetup? paper, CancellationToken cancellationToken)
		{
			Status.Text = Texts.SendingToPrinter;

			// The preview already shows the pages for its own options.
			var pages = paper == null && Preview.Document is { } shown ? shown : await job.Paginate (CreateOptions (paper), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			return pages.PageSizes.IsEmpty ? throw new IOException (Texts.NothingToPrint) : pages;
		}

		async void OnSavePdf (object? sender, RoutedEventArgs e)
		{
			if (Preview.Document is not { } pages)
				return;

			var file = await StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
				Title = Texts.SavePdfTitle,
				SuggestedFileName = Path.ChangeExtension (ReaderAttachment.MessageFileName (job.Title), ".pdf"),
				DefaultExtension = "pdf",
				ShowOverwritePrompt = true,
				FileTypeChoices = [new FilePickerFileType (Texts.PdfFile) { Patterns = ["*.pdf"], MimeTypes = ["application/pdf"] }]
			});

			if (file?.TryGetLocalPath () is not { } path)
				return;

			try {
				await Task.Run (() => SavePdf (pages, job.Title, path));
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				Status.Text = string.Format (Texts.CannotSavePdf, ex.Message);
			}
		}

		/// <summary>
		/// Writes the pages to a PDF file, which replaces an existing one only when it is complete.
		/// </summary>
		/// <param name="pages">The pages from the preview.</param>
		/// <param name="title">The title of the document.</param>
		/// <param name="path">The path of the file.</param>
		/// <exception cref="IOException">
		/// The file could not be written.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// The user cannot write to the folder or the file.
		/// </exception>
		internal static void SavePdf (PaginatedDocument pages, string title, string path)
		{
			var temp = Path.Combine (Path.GetDirectoryName (path)!, Path.GetRandomFileName ());

			try {
				using (var stream = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
					pages.WritePdf (stream, new PdfDetails { Title = title });

				File.Move (temp, path, true);
			} finally {
				File.Delete (temp);
			}
		}

		void OnClose (object? sender, RoutedEventArgs e)
		{
			Close ();
		}
	}
}
