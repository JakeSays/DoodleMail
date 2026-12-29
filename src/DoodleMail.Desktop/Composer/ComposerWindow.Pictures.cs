// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		async void OnInsertPicture (object? sender, RoutedEventArgs e)
		{
			await ChoosePictureAsync (HtmlField, Status);
		}

		/// <summary>
		/// Inserts a local picture into the target editor or displays the decoding error without changing the selection.
		/// </summary>
		/// <remarks>
		/// The editor retains the picture bytes, so the source file need not remain open after insertion.
		/// Canceling the picker or selecting a file without a local path leaves the editor unchanged.
		/// </remarks>
		/// <param name="editor">The editor whose selection receives the picture.</param>
		/// <param name="status">The status field for file access, format and size errors.</param>
		/// <returns>A task that completes when the picker and any insertion attempt have finished.</returns>
		internal static async Task ChoosePictureAsync (HtmlEditor editor, TextBlock status)
		{
			if (TopLevel.GetTopLevel (editor) is not { } top)
				return;

			var files = await top.StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
				Title = Localization.Composer.InsertPicture,
				FileTypeFilter = [new FilePickerFileType (Localization.Composer.Pictures) {
					Patterns = ["*.png", "*.apng", "*.jpg", "*.jpeg", "*.jpe", "*.jfif", "*.pjp", "*.pjpeg", "*.gif", "*.bmp", "*.ico", "*.tif", "*.tiff", "*.webp", "*.avif"]
				}]
			});

			if (files.Count == 0 || files[0].TryGetLocalPath () is not { } path)
				return;

			try {
				using var file = File.OpenRead (path);

				if (!await editor.InsertPictureAsync (ReadPictureFile (file, path)))
					status.Text = string.Format (Localization.Composer.CannotInsertPicture, "It could not be decoded. Attach the original file.");

				editor.FocusEditor ();
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException) {
				status.Text = string.Format (Localization.Composer.CannotInsertPicture, ex.Message);
			} catch (OperationCanceledException) {
				// The window closed in the meantime.
			}
		}

		/// <summary>
		/// Reads a picture file, converting formats that mail readers may not show to PNG.
		/// </summary>
		/// <returns>The picture to send.</returns>
		static ComposerPicture ReadPictureFile (FileStream file, string path)
		{
			if (file.Length > ComposerPicture.MaxBytes)
				throw new NotSupportedException ("Choose a picture no larger than 20 MiB.");

			Span<byte> header = stackalloc byte[21];
			var signature = header[..file.ReadAtLeast (header, header.Length, throwOnEndOfStream: false)];

			file.Position = 0;

			bool icon = signature.StartsWith ((ReadOnlySpan<byte>) [0, 0, 1, 0]);
			bool tiff = signature.StartsWith ("II*\0"u8) || signature.StartsWith ("MM\0*"u8);
			bool webp = signature.Length >= 12 && signature.StartsWith ("RIFF"u8) && signature[8..].StartsWith ("WEBP"u8);

			if (!icon && !tiff && !webp && !signature.StartsWith ("BM"u8) && !PictureConverter.IsAvif (signature)) {
				var original = ComposerPicture.Read (Guid.NewGuid (), file, path);

				using var source = new MemoryStream (original.Bytes, false);

				PictureConverter.CheckBitmap (source);

				return original;
			}

			// Skia decodes only the first frame of an animation.
			if (webp && signature.Length >= 21 && signature[12..].StartsWith ("VP8X"u8) && (signature[20] & 2) != 0)
				throw new NotSupportedException ("Attach the animated WebP to keep its animation, or insert a still image.");

			if (tiff)
				throw new NotSupportedException ("TIFF pictures cannot be inserted. Convert the picture to PNG or attach the original file.");

			return PictureConverter.ConvertBitmap (file, path);
		}
	}
}
