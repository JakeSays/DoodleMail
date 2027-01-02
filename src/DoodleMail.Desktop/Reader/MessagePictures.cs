// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using HyperText.Layout.Loading;
using HyperText.Painting.Loading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Downloads one remote picture.
	/// </summary>
	/// <param name="uri">The address of the picture.</param>
	/// <param name="isTrusted">Checks the permission of a host before each request, or null after an explicit request of the user.</param>
	/// <param name="cancellationToken">Cancels the download.</param>
	/// <returns>A task yielding the picture.</returns>
	internal delegate Task<ReaderImage> PictureDownload (Uri uri, Func<string, bool>? isTrusted, CancellationToken cancellationToken);

	/// <summary>
	/// Supplies the reader with the pictures of one message, and remembers which remote ones the user has approved.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The viewer never opens a connection. Every file that the message needs is a request to this class, including the background
	/// pictures of style sheets. Remote pictures stay blocked until their host is trusted or the user downloads them for this message.
	/// Remote style sheets and fonts are always blocked.
	/// </para>
	/// <para>
	/// Each message keeps its own state, so a one-time download does not apply to other messages from the same host.
	/// With a cache, the approval and the pictures are still there when the user opens the message again, and a stored picture
	/// does not need a connection. All members belong to the UI thread.
	/// </para>
	/// </remarks>
	internal sealed class MessagePictures : ResourceProvider
	{
		/// <summary>
		/// The number of different remote pictures that one message can request.
		/// </summary>
		internal const int MaxRemotePictures = 64;

		/// <summary>
		/// The total size of the remote pictures that the reader keeps for one message.
		/// </summary>
		internal const int MaxBytes = 24 * 1024 * 1024;

		const int ParallelDownloads = 4;
		const string LimitReached = "24 MiB per-message image limit reached";

		readonly EmbeddedPictures embedded;
		readonly Func<string, bool> isTrusted;
		readonly PictureDownload download;
		readonly MessageImageCache? cache;
		readonly MessageImageCache.Key key;
		readonly List<Uri> remote = [];
		readonly Dictionary<Uri, ReaderImage> downloaded = [];
		readonly Dictionary<Uri, string> failures = [];
		readonly SemaphoreSlim slots = new SemaphoreSlim (ParallelDownloads);
		Dictionary<string, ReaderImage> saved = [];
		Task? restoring;
		bool started, approved;
		int bytes, pending;
		string? problem;

		/// <summary>
		/// Creates the pictures of a message. This does not start any download.
		/// </summary>
		/// <param name="embedded">The pictures from the MIME parts of the message.</param>
		/// <param name="isTrusted">Checks whether pictures from an ASCII host name may load automatically.</param>
		/// <param name="download">Downloads a picture, or null for the usual connection.</param>
		/// <param name="cache">Stores the approval and the downloaded pictures, or null to keep them only in memory.</param>
		/// <param name="key">The message in the cache.</param>
		internal MessagePictures (EmbeddedPictures embedded, Func<string, bool> isTrusted, PictureDownload? download = null,
			MessageImageCache? cache = null, MessageImageCache.Key key = default)
		{
			this.embedded = embedded;
			this.isTrusted = isTrusted;
			this.download = download ?? RemoteImageDownload.FetchAsync;
			this.cache = cache;
			this.key = key;
		}

		/// <summary>
		/// Raised when the message requested another remote picture or a download ended.
		/// </summary>
		/// <remarks>
		/// This can happen during a layout pass, so a handler should not change its controls immediately.
		/// </remarks>
		internal event Action? Changed;

		/// <summary>
		/// Gets whether to offer a one-time download for this message.
		/// </summary>
		/// <remarks>
		/// Pictures from trusted hosts only count after their automatic download has ended, so that the user can retry it.
		/// </remarks>
		/// <value>True if a missing picture needs permission or can be retried.</value>
		internal bool CanDownload {
			get {
				bool automatic = !started || pending > 0;

				return !approved && remote.Exists (uri => !downloaded.ContainsKey (uri) && (!automatic || !isTrusted (uri.IdnHost)));
			}
		}

		/// <summary>
		/// Gets the explanation for pictures that could not be downloaded.
		/// </summary>
		/// <value>The text for the picture banner, or an empty string if nothing failed or downloads are still active.</value>
		internal string Status {
			get {
				if (problem != null)
					return problem;

				if (failures.Count == 0 || pending > 0)
					return string.Empty;

				return Plural.Format (nameof (Localization.Counts.ImageErrorsOther), failures.Count, string.Join ("; ", failures.Values.Distinct ().Order ()));
			}
		}

		/// <summary>
		/// Lists permissions that can be changed for the remote pictures of this message.
		/// </summary>
		/// <param name="trusted">Current exact and wildcard image permissions.</param>
		/// <returns>Distinct exact hosts followed by applicable wildcard patterns.</returns>
		internal IEnumerable<string> PermissionOptions (IReadOnlySet<string> trusted)
		{
			return ImageDomains.PermissionOptions (remote, trusted);
		}

		/// <summary>
		/// Permits downloads for an approved message and from trusted hosts, because the message is visible now.
		/// </summary>
		/// <returns>True if the viewer has to request its blocked pictures again.</returns>
		internal bool Start ()
		{
			if (started)
				return false;

			started = true;
			Changed?.Invoke ();
			return remote.Exists (uri => !downloaded.ContainsKey (uri) && IsPermitted (uri));
		}

		/// <summary>
		/// Permits the download of all remote pictures of this message. The viewer has to request them again.
		/// </summary>
		internal void Approve ()
		{
			started = approved = true;
			problem = null;
			failures.Clear ();

			if (cache != null)
				_ = cache.ApproveAsync (key);

			Changed?.Invoke ();
		}

		/// <summary>
		/// Shows an error of another operation in the picture banner until the next download.
		/// </summary>
		/// <param name="text">The explanation for the user.</param>
		internal void ReportProblem (string text)
		{
			problem = text;
			Changed?.Invoke ();
		}

		/// <summary>
		/// Finds a picture that is already available, without requesting it.
		/// </summary>
		/// <param name="source">The reference in the markup.</param>
		/// <returns>The embedded or downloaded picture, or null if there is none.</returns>
		internal ReaderImage? Find (string source)
		{
			return embedded.Find (source) ?? (Uri.TryCreate (source, UriKind.Absolute, out var uri) ? downloaded.GetValueOrDefault (uri) : null);
		}

		bool IsPermitted (Uri uri)
		{
			return approved || isTrusted (uri.IdnHost);
		}

		async Task RestoreAsync (MessageImageCache cache)
		{
			if (await cache.ReadAsync (key) is not { } entry)
				return;

			saved = entry.Images;
			approved |= entry.Approved;
			Changed?.Invoke ();
		}

		bool Restore (Uri uri)
		{
			if (!saved.Remove (MessageImageCache.ImageHash (uri), out var picture) || picture.Bytes.Length > MaxBytes - bytes)
				return false;

			downloaded.Add (uri, picture);
			bytes += picture.Bytes.Length;
			Changed?.Invoke ();
			return true;
		}

		/// <summary>
		/// Loads a picture from the message or the cache, or downloads it if this is permitted.
		/// </summary>
		/// <param name="request">The file that the message refers to.</param>
		/// <param name="cancellationToken">Cancels the download when the reader closes the message.</param>
		/// <returns>
		/// A task yielding the file, or null if it is not eligible or could not be downloaded. A picture that waits for permission is not
		/// downloaded, so the viewer shows a placeholder instead of a broken picture.
		/// </returns>
		public override async Task<ResourceContent?> Load (ResourceRequest request, CancellationToken cancellationToken)
		{
			if (request.Kind != ResourceKind.Image)
				return null;

			if (embedded.Find (request.Uri) is { } part)
				return new ResourceContent (part.Bytes);

			if (!Uri.TryCreate (request.ResolvedUri, UriKind.Absolute, out var uri) || !RemoteImageDownload.IsEligible (uri))
				return null;

			if (!remote.Contains (uri)) {
				if (remote.Count >= MaxRemotePictures)
					return null;

				remote.Add (uri);
				Changed?.Invoke ();
			}

			if (cache != null)
				await (restoring ??= RestoreAsync (cache));

			bool permitted = IsPermitted (uri);

			if (permitted && !downloaded.ContainsKey (uri))
				Restore (uri);

			if (downloaded.TryGetValue (uri, out var known))
				return new ResourceContent (known.Bytes);

			if (!started || !permitted)
				return ResourceContent.NotDownloaded;

			return await DownloadAsync (uri, cancellationToken) is { } picture ? new ResourceContent (picture.Bytes) : null;
		}

		async Task<ReaderImage?> DownloadAsync (Uri uri, CancellationToken cancellationToken)
		{
			var permission = approved ? null : isTrusted;

			pending++;
			problem = null;
			failures.Remove (uri);
			Changed?.Invoke ();

			try {
				await slots.WaitAsync (cancellationToken);

				try {
					if (bytes >= MaxBytes) {
						failures[uri] = LimitReached;
						return null;
					}

					var picture = await download (uri, permission, cancellationToken);

					if (picture.Bytes.Length > MaxBytes - bytes) {
						failures[uri] = LimitReached;
						return null;
					}

					if (downloaded.TryAdd (uri, picture)) {
						bytes += picture.Bytes.Length;

						if (cache != null)
							_ = cache.SaveAsync (key, uri, picture);
					}

					return picture;
				} finally {
					slots.Release ();
				}
			} catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException) {
				if (!cancellationToken.IsCancellationRequested)
					failures[uri] = FailureReason (ex);

				return null;
			} finally {
				pending--;
				Changed?.Invoke ();
			}
		}

		static string FailureReason (Exception error)
		{
			return error switch {
				HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded, StatusCode: { } status } when (int) status is >= 300 and < 400 =>
					$"limit of {RemoteImageDownload.MaxRedirects} redirects reached (HTTP {(int) status})",
				HttpRequestException { StatusCode: { } status } when (int) status is >= 300 and < 400 => $"redirect not followed (HTTP {(int) status})",
				HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "the server denied access (HTTP 403)",
				HttpRequestException { StatusCode: { } status } => $"HTTP {(int) status}",
				HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "secure connection failed",
				HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "host name lookup failed",
				HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => "image exceeds the download limit",
				OperationCanceledException => "request timed out",
				InvalidDataException => "unsupported image format",
				IOException => "response could not be read",
				_ => "request blocked or connection failed"
			};
		}
	}
}
