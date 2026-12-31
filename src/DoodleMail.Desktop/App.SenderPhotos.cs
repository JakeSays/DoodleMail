// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using DoodleMail.Storage;
using MailWindow = DoodleMail.Desktop.MainWindow;

namespace DoodleMail.Desktop
{
	public partial class App
	{
		// Unlike URLs in message bodies, this endpoint is fixed by the application.
		static readonly HttpClient gravatar = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
			BaseAddress = new Uri ("https://gravatar.com/avatar/"),
			Timeout = TimeSpan.FromSeconds (10),
			MaxResponseContentBufferSize = 256 * 1024
		};

		/// <summary>
		/// Carries a badge image and the explanation displayed in its tooltip.
		/// </summary>
		/// <remarks>
		/// Multiple badges may share the cached bitmap. A badge must not dispose it when the sender changes.
		/// </remarks>
		/// <param name="Source">Decoded photo or logo, or null to keep the initials badge.</param>
		/// <param name="Status">Identifies the photo source or explains why no image was displayed.</param>
		internal sealed record PhotoResult (Bitmap? Source, string Status)
		{
			/// <summary>
			/// Indicates a failed refresh rather than a confirmed absence or loss of BIMI eligibility.
			/// </summary>
			internal bool RefreshFailed { get; init; }

			/// <summary>
			/// Indicates a confirmed remote miss, not an interrupted or failed lookup.
			/// </summary>
			internal bool Missing { get; init; }
		}

		/// <summary>
		/// Caches access tokens for a mailbox's contact and directory photo lookups.
		/// </summary>
		/// <remarks>
		/// Concurrent lookups share one renewal task. A token with a minute or less remaining is renewed before use.
		/// </remarks>
		sealed class PhotoGrant
		{
			/// <summary>
			/// Account store that persists the protected credential after a token renewal.
			/// </summary>
			internal readonly AccountBook Book;

			/// <summary>
			/// Mailbox whose provider and identity are used for photo authorization.
			/// </summary>
			internal readonly MailAccount Account;

			/// <summary>
			/// In-memory provider access token, or null before the first successful token request.
			/// </summary>
			internal string? Token;

			/// <summary>
			/// Expiration of the current access token, used to renew it before a lookup.
			/// </summary>
			internal DateTimeOffset Expires;

			/// <summary>
			/// Token renewal shared by concurrent badge requests for this grant.
			/// </summary>
			internal Task<string>? Refresh;

			/// <summary>
			/// Associates the mailbox with its credential store without acquiring a token until a badge needs it.
			/// </summary>
			/// <remarks>
			/// The grant retains the caller's account book for later renewals and does not take ownership of it.
			/// </remarks>
			/// <param name="book">Store for renewed credentials.</param>
			/// <param name="account">Mailbox that authorized photo access.</param>
			internal PhotoGrant (AccountBook book, MailAccount account)
			{
				Book = book;
				Account = account;
			}
		}

		/// <summary>
		/// Shares photo lookups on the UI thread and retains the last thumbnail during refresh.
		/// </summary>
		/// <remarks>
		/// Sharing downloaded artwork must never share a message's DMARC verdict.
		/// </remarks>
		internal sealed class PhotoCache<TKey> where TKey : notnull
		{
			sealed class Entry
			{
				internal Task<PhotoResult> Photo = null!;
				internal DateTimeOffset Expires;
				internal PhotoResult? LastResult;
				internal Action<PhotoResult>? Preview;
				internal List<Func<bool>>? Waiting;
				internal long LastUsed;
			}

			readonly Dictionary<TKey, Entry> entries = [];
			readonly TimeProvider clock;
			long use;

			event Action<TKey, PhotoResult>? ImageAvailable;

			/// <summary>
			/// Creates a cache for one photo source.
			/// </summary>
			/// <param name="clock">Clock used for the refresh interval, or null for the system clock.</param>
			internal PhotoCache (TimeProvider? clock = null)
			{
				this.clock = clock ?? TimeProvider.System;
			}

			/// <summary>
			/// Shows new artwork for this exact key while a badge checks higher-priority sources.
			/// </summary>
			/// <remarks>
			/// Observing another badge's lookup never starts a download or changes the final result.
			/// </remarks>
			internal async Task<PhotoResult> PreviewWhileWaitingAsync (TKey key, Task<PhotoResult> lookup, Action<PhotoResult> preview)
			{
				Action<TKey, PhotoResult> received = (updated, image) => {
					if (!lookup.IsCompleted && EqualityComparer<TKey>.Default.Equals (key, updated))
						preview (image);
				};

				ImageAvailable += received;

				try {
					return await lookup;
				} finally {
					ImageAvailable -= received;
				}
			}

			/// <summary>
			/// Shares in-flight work and periodically rechecks local state and message eligibility.
			/// The disk cache independently determines when a remote download is needed.
			/// </summary>
			/// <param name="key">Identity appropriate to this source.</param>
			/// <param name="load">Starts the lookup on a cache miss and publishes any stale thumbnail from disk.</param>
			/// <param name="preview">Displays an interim thumbnail while the shared request is pending.</param>
			/// <param name="slots">Limits distinct loads, not the number of badges sharing a load.</param>
			/// <param name="current">Checks whether this badge still needs the queued lookup.</param>
			/// <param name="stop">Cancels queued work when the photo session changes.</param>
			/// <returns>The shared lookup, including a new attempt after cancellation or failure.</returns>
			internal Task<PhotoResult> GetAsync (TKey key, Func<Action<PhotoResult>, Task<PhotoResult>> load, Action<PhotoResult> preview,
				SemaphoreSlim? slots = null, Func<bool>? current = null, CancellationToken stop = default)
			{
				if (entries.TryGetValue (key, out var entry)) {
					entry.LastUsed = ++use;

					if (!entry.Photo.IsCompleted) {
						if (current != null)
							entry.Waiting?.Add (current);

						entry.Preview += preview;

						if (entry.LastResult?.Source != null)
							preview (entry.LastResult);

						return entry.Photo;
					}

					if (entry.Photo.IsCompletedSuccessfully && entry.Expires > clock.GetUtcNow ())
						return entry.Photo;
				} else {
					entry = new Entry { LastUsed = ++use };
					entries.Add (key, entry);
				}

				entry.Preview = preview;
				entry.Waiting = current != null ? [current] : null;

				return entry.Photo = LoadAsync (key, entry, load, slots, stop);
			}

			async Task<PhotoResult> LoadAsync (TKey key, Entry entry, Func<Action<PhotoResult>, Task<PhotoResult>> load,
				SemaphoreSlim? slots, CancellationToken stop)
			{
				bool acquired = false;

				try {
					if (slots != null) {
						await slots.WaitAsync (stop);
						acquired = true;
					}

					stop.ThrowIfCancellationRequested ();

					if (entry.Waiting != null && !entry.Waiting.Any (current => current ())) {
						entries.Remove (key);
						return new PhotoResult (null, "Sender photo no longer requested.");
					}

					entry.Waiting = null;

					var result = await load (image => {
						entry.LastResult = image;
						entry.Preview?.Invoke (image);
						if (image.Source != null && entries.GetValueOrDefault (key) == entry)
							ImageAvailable?.Invoke (key, image);
					});

					entry.Expires = clock.GetUtcNow ().AddMinutes (15);

					if (result.RefreshFailed && entry.LastResult?.Source != null)
						return entry.LastResult;

					var previous = entry.LastResult;

					entry.LastResult = result;

					if (result.Source != null && result.Source != previous?.Source && entries.GetValueOrDefault (key) == entry)
						ImageAvailable?.Invoke (key, result);

					return result;
				} finally {
					if (acquired)
						slots!.Release ();

					entry.Waiting = null;
					entry.Preview = null;

					// A burst of concurrent requests can exceed the limit. Never evict pending work.
					if (entries.Count > 256 && entries.GetValueOrDefault (key) == entry) {
						var oldest = entries.Where (pair => pair.Value.Preview == null).OrderBy (pair => pair.Value.LastUsed).First ();

						entries.Remove (oldest.Key);
					}
				}
			}

			/// <summary>
			/// Gets the last usable image for this exact key without queuing a lookup.
			/// </summary>
			/// <returns>The image and its source description, or null when none is available.</returns>
			internal PhotoResult? CachedImage (TKey key)
			{
				var result = entries.GetValueOrDefault (key)?.LastResult;

				return result?.Source != null ? result : null;
			}

			/// <summary>
			/// Checks whether the last completed lookup confirmed that this image was missing.
			/// </summary>
			internal bool IsMissing (TKey key)
			{
				return entries.GetValueOrDefault (key)?.LastResult?.Missing == true;
			}

			/// <summary>
			/// Finds the most recently refreshed matching artwork without starting a lookup.
			/// </summary>
			internal Bitmap? FindImage (Func<TKey, bool> matches)
			{
				var cutoff = DateTimeOffset.MinValue;
				Bitmap? latest = null;

				foreach (var (key, entry) in entries) {
					if (entry.Expires > cutoff && entry.LastResult?.Source is { } image && matches (key)) {
						cutoff = entry.Expires;
						latest = image;
					}
				}

				return latest;
			}

			/// <summary>
			/// Forgets results and pending requests when permissions change.
			/// </summary>
			internal void Clear ()
			{
				entries.Clear ();
			}
		}

		readonly SemaphoreSlim photoSlots;
		readonly SenderImageCache senderImages;
		readonly ConditionalWeakTable<byte[], Task<Bitmap>> thumbnails = new ConditionalWeakTable<byte[], Task<Bitmap>> ();
		readonly PhotoCache<SenderPhotoKey> photos = new PhotoCache<SenderPhotoKey> ();
		readonly PhotoCache<(SenderPhotoKey Message, string Domain)> bimi = new PhotoCache<(SenderPhotoKey, string)> ();
		readonly PhotoCache<string> gravatars = new PhotoCache<string> ();
		readonly PhotoCache<(bool Bimi, string Url)> logos = new PhotoCache<(bool, string)> ();
		readonly Lazy<DkimDnsResolver> logoDns = new Lazy<DkimDnsResolver> ();
		readonly Dictionary<Guid, PhotoGrant> grants = new Dictionary<Guid, PhotoGrant> ();
		readonly HashSet<SenderPhoto> badges = new HashSet<SenderPhoto> ();
		CancellationTokenSource photoSession = new CancellationTokenSource ();
		(bool Bimi, bool Gravatar, bool Favicons) photoOptions;

		/// <summary>
		/// Requests that HTML conversation badges discard photos and reapply current permissions.
		/// </summary>
		internal event Action? PhotoPermissionsChanged;

		/// <summary>
		/// Applies the saved network permissions for sender images to all visible badges.
		/// </summary>
		/// <remarks>
		/// All permissions are applied together so saving several changes cannot start a lookup under intermediate settings.
		/// </remarks>
		internal void ApplySenderPhotos ()
		{
			photoOptions = Preferences.User.SenderPhotos;
			RestartPhotos ();
		}

		/// <summary>
		/// Registers or forgets a mailbox for provider photo lookup and invalidates stale badges.
		/// </summary>
		/// <param name="book">Account store used to persist credential renewals.</param>
		/// <param name="account">Mailbox whose photo lookup settings changed.</param>
		/// <param name="enabled">Whether the mailbox is available for photo lookups.</param>
		internal Task SetPhotoAccountAsync (AccountBook book, MailAccount account, bool enabled)
		{
			bool registered = grants.Remove (account.Id);

			if (enabled) {
				grants[account.Id] = new PhotoGrant (book, account);

				if (!registered)
					RestartPhotos ();
			}

			return registered ? InvalidateContactPhotosAsync (account.Id) : Task.CompletedTask;
		}

		/// <summary>
		/// Invalidates a provider's cached lookups after editing its contacts or removing its account.
		/// </summary>
		/// <remarks>
		/// Queue deletion before visible badges start new reads. Local contacts have no disk thumbnails.
		/// </remarks>
		/// <param name="account">The provider account, or null for local contacts.</param>
		/// <param name="hashes">Contact and address keys to forget, or null for the entire account.</param>
		internal Task InvalidateContactPhotosAsync (Guid? account, IReadOnlyCollection<string>? hashes = null)
		{
			photoSession.Cancel ();

			var removal = account.HasValue ? senderImages.RemoveAsync (account.Value, hashes) : Task.CompletedTask;

			RestartPhotos ();
			return removal;
		}

		/// <summary>
		/// Discards cached lookups and refreshes visible badges after contact photos or their permissions change.
		/// </summary>
		internal void RestartPhotos ()
		{
			photoSession.Cancel ();
			photoSession.Dispose ();
			photos.Clear ();
			bimi.Clear ();
			gravatars.Clear ();
			logos.Clear ();
			thumbnails.Clear ();

			foreach (var grant in grants.Values)
				grant.Refresh = null;

			photoSession = new CancellationTokenSource ();

			foreach (var image in badges)
				UpdatePhoto (image);

			PhotoPermissionsChanged?.Invoke ();
		}

		/// <summary>
		/// Tracks an avatar while it is in the visual tree and starts its lookup.
		/// </summary>
		/// <param name="image">The badge to refresh when photo permissions change.</param>
		internal void AttachPhoto (SenderPhoto image)
		{
			badges.Add (image);
			UpdatePhoto (image);
		}

		/// <summary>
		/// Stops refreshing an avatar that left the visual tree.
		/// </summary>
		/// <param name="image">The departing badge. Other badges can still use its shared lookup.</param>
		internal void DetachPhoto (SenderPhoto image)
		{
			badges.Remove (image);
		}

		/// <summary>
		/// Restarts the lookup after an avatar's sender or visibility changed.
		/// </summary>
		/// <param name="image">The badge whose current sender key and visibility determine whether to load a photo.</param>
		internal void RefreshPhoto (SenderPhoto image)
		{
			UpdatePhoto (image);
		}

		/// <summary>
		/// Retries visible IMAP sender badges that could not check BIMI before the reader cached the message.
		/// </summary>
		/// <param name="key">The offline IMAP membership key, not a server UID.</param>
		internal void MessageCached (Guid key)
		{
			if (photoOptions.Bimi) {
				foreach (var image in badges.Where (image => image.Key?.MessageKey == key))
					UpdatePhoto (image);
			}
		}

		/// <summary>
		/// Gets permitted artwork to display while a badge lookup is pending.
		/// </summary>
		/// <remarks>
		/// A previously verified BIMI image applies only to the same message. A favicon is keyed by domain.
		/// </remarks>
		PhotoResult? CachedBadge (SenderPhotoKey key, string? domain, Uri? favicon)
		{
			var photo = photos.CachedImage (key with { MessageKey = null });

			if (photo != null || key.Address.Length == 0 || key.ContactId != null && key.AccountId == Guid.Empty)
				return photo;

			if (photoOptions.Bimi && domain != null && bimi.CachedImage ((key, domain)) is { } brand)
				return brand;

			if (photoOptions.Gravatar && gravatars.CachedImage (key.Address) is { } avatar)
				return avatar;

			return favicon != null ? logos.CachedImage ((false, favicon.AbsoluteUri)) : null;
		}

		static SenderImageCache.Key ProviderKey (PhotoGrant grant, SenderPhotoKey key)
		{
			var provider = grant.Account.Provider == MailHost.Gmail ? "Google People" : "Microsoft Graph";

			return new SenderImageCache.Key (provider, SenderImageCache.ProviderHash (key.ContactId, key.Address), grant.Account.Id);
		}

		static SenderImageCache.Key GravatarKey (string address)
		{
			return new SenderImageCache.Key ("gravatar", SenderImage.Hash (address.Trim ().ToLowerInvariant ()));
		}

		static string PhotoSource (SenderImageCache.Key key)
		{
			return key.Source switch {
				"favicon" => "Website icon from Google based on the email domain. This does not verify the sender.",
				"bimi" => "BIMI logo published by the domain. No mark certificate was checked.",
				"gravatar" => "Photo from Gravatar.",
				_ => $"Photo from {key.Source}."
			};
		}

		async Task<(PhotoResult Image, bool Favicon)?> DiskBadgeAsync (SenderPhotoKey key, string? domain, Uri? favicon, CancellationToken stop)
		{
			var keys = new List<SenderImageCache.Key> (4);

			if (key.AccountId is { } account && grants.TryGetValue (account, out var grant)) {
				keys.Add (ProviderKey (grant, key));

				if (key.ContactId != null && key.Address.Length > 0)
					keys.Add (ProviderKey (grant, key with { ContactId = null }));
			}

			// A URL in the logo cache cannot authorize BIMI for this message.
			if (key.Address.Length > 0 && (key.ContactId == null || key.AccountId != Guid.Empty)) {
				if (photoOptions.Gravatar)
					keys.Add (GravatarKey (key.Address));

				if (favicon != null)
					keys.Add (SenderImageCache.LogoKey (favicon, false));
			}

			if (await senderImages.PreviewAsync (keys, domain, stop) is not { } hit)
				return null;

			stop.ThrowIfCancellationRequested ();

			try {
				var image = await DecodeThumbnailAsync (hit.Png, stop);

				return (new PhotoResult (image, PhotoSource (hit.Key)), hit.Key.Source == "favicon");
			} catch (Exception ex) when (IsThumbnailError (ex)) {
				Trace.TraceWarning ("Could not preview sender thumbnail ({0}).", ex.GetType ().Name);
				return null;
			}
		}

		async void UpdatePhoto (SenderPhoto image)
		{
			var request = ++image.LookupVersion;

			if (image.Address is DomainBadge domain) {
				image.Source = photoOptions.Bimi ? bimi.FindImage (key => key.Domain == domain.Host) : null;
				ToolTip.SetTip (image, Localization.Shell.DomainArtworkDoesNotVerifyIndividualMessages);
				return;
			}

			if (image.Key is not { } address || address.ContactId == null && address.Address.IndexOf ('@') <= 0) {
				image.Source = null;
				ToolTip.SetTip (image, Localization.Shell.NoSenderAddressToLookUp);
				return;
			}

			bool shown = false;
			var lookup = ReadBadgeAsync (address, () => request == image.LookupVersion && image.CanLoad (address), preview => {
				shown = true;
				image.Source = preview.Source;
				ToolTip.SetTip (image, preview.Status);
			});

			if (!shown && (!lookup.IsCompletedSuccessfully || lookup.Result == null)) {
				image.Source = null;
				ToolTip.SetTip (image, Localization.Shell.LookingUpSenderPhoto);
			}

			var result = await lookup;

			if (result != null && request == image.LookupVersion && Equals (image.Key, address)) {
				image.Source = result.Source;
				ToolTip.SetTip (image, result.Status);
			}
		}

		/// <summary>
		/// Looks up a visible sender using the mailbox's permissions and shared cache.
		/// </summary>
		/// <remarks>
		/// Requests for the same key share a task in memory. Restarting the photo session cancels
		/// pending lookups and clears decoded images. Disk artwork never authorizes a lookup.
		/// </remarks>
		/// <param name="address">The sender key identifying the mailbox, address and optional contact.</param>
		/// <param name="current">Checks whether the badge may still display a result for this key.</param>
		/// <param name="preview">Displays an available memory or disk thumbnail while the lookup is pending.</param>
		/// <returns>The photo, sender logo or initials status, or null if the badge is stale or the photo session was canceled.</returns>
		internal async Task<PhotoResult?> ReadBadgeAsync (SenderPhotoKey address, Func<bool> current, Action<PhotoResult> preview)
		{
			if (!current ())
				return null;

			var stop = photoSession.Token;
			var domain = address.MessageKey.HasValue && (photoOptions.Bimi || photoOptions.Favicons) ? SenderLogos.Domain (address.Address) : null;
			var favicon = photoOptions.Favicons && domain != null ? SenderLogos.Favicon (domain) : null;
			Bitmap? shown = null;
			Action<PhotoResult> show = image => {
				if (!stop.IsCancellationRequested && current () && shown != image.Source) {
					shown = image.Source;
					preview (image);
				}
			};

			try {
				var lookup = LookupBadgeAsync (address, domain, favicon, current, show, stop);

				if (!lookup.IsCompleted) {
					bool allowFavicon = true;
					var exact = favicon;

					if (favicon != null && domain != null && logos.IsMissing ((false, favicon.AbsoluteUri)))
						favicon = SenderLogos.FaviconFallback (domain);

					if (shown == null && CachedBadge (address, domain, favicon) is { } cached)
						show (cached);

					if (favicon != null) {
						lookup = logos.PreviewWhileWaitingAsync ((false, favicon.AbsoluteUri), lookup, image => {
							if (allowFavicon && CachedBadge (address, domain, favicon)?.Source == image.Source)
								show (image);
						});
					}

					// Disk hits need not wait for a network slot or for higher-priority sources.
					if (shown == null) {
						var disk = DiskBadgeAsync (address, domain, exact, stop);

						if (await Task.WhenAny (lookup, disk) == disk && await disk is { } hit && !lookup.IsCompleted && shown == null) {
							allowFavicon = hit.Favicon;
							show (hit.Image);
						}
					}
				}

				var result = await lookup;

				return !stop.IsCancellationRequested && current () ? result : null;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				return null;
			}
		}

		async Task<PhotoResult> LookupBadgeAsync (SenderPhotoKey key, string? domain, Uri? favicon, Func<bool> current, Action<PhotoResult> preview, CancellationToken stop)
		{
			var grant = key.AccountId.HasValue ? grants.GetValueOrDefault (key.AccountId.Value) : null;
			var contact = key with { MessageKey = null };
			var result = await photos.GetAsync (contact, publish => LookupPhotoAsync (grant, contact, publish, stop), preview, photoSlots, current, stop);

			stop.ThrowIfCancellationRequested ();

			if (result.Source != null || key.Address.Length == 0 || key.ContactId != null && key.AccountId == Guid.Empty || !current ())
				return result;

			if (photoOptions.Bimi && domain != null && key.MessageKey is { } id && MainWindow is MailWindow window &&
				window.CachedSenderSource (key.AccountId, id) is { } open) {

				try {
					result = await bimi.GetAsync ((key, domain), publish => LookupBimiAsync (open, domain, publish, stop), preview, photoSlots, current, stop);
				} catch (FileNotFoundException) {
					// The reader can retry this message once its original MIME bytes are available.
					result = new PhotoResult (null, "BIMI needs a locally available message.");
				}

				stop.ThrowIfCancellationRequested ();

				if (result.Source != null || !current ())
					return result;
			}

			if (photoOptions.Gravatar) {
				var photo = await gravatars.GetAsync (key.Address, publish => LoadPhotoAsync (key.Address, publish, stop), preview, photoSlots, current, stop);

				stop.ThrowIfCancellationRequested ();

				result = photo with { Status = result.Status + " " + photo.Status };

				if (result.Source != null || !current ())
					return result;
			}

			if (favicon != null && domain != null) {
				var icon = await LoadLogoAsync (favicon, false, preview, stop, current);

				if (icon.Missing && !stop.IsCancellationRequested && current () && SenderLogos.FaviconFallback (domain) is { } fallback)
					icon = await LoadLogoAsync (fallback, false, preview, stop, current);

				return icon.Source != null ? icon : icon with { Status = result.Status + " " + icon.Status };
			}

			return result;
		}

		async Task<PhotoResult> LookupBimiAsync (Func<Stream> open, string domain, Action<PhotoResult> preview, CancellationToken stop)
		{
			try {
				var uri = await Task.Run (async () => {
					using var timeout = CancellationTokenSource.CreateLinkedTokenSource (stop);
					using var source = open ();

					timeout.CancelAfter (TimeSpan.FromSeconds (10));

					return await SenderLogos.FindBimiAsync (source, domain, logoDns.Value, timeout.Token);
				}, stop);

				stop.ThrowIfCancellationRequested ();

				if (uri == null)
					return new PhotoResult (null, "No eligible BIMI logo for this message.");

				var result = await LoadLogoAsync (uri, true, preview, stop);

				stop.ThrowIfCancellationRequested ();

				if (result.Source != null) {
					foreach (var image in badges) {
						if (image.Address is DomainBadge badge && badge.Host == domain)
							image.Source = result.Source;
					}
				}

				return result;
			} catch (Exception ex) when (ex is not FileNotFoundException && (MailWindow.IsConnectionError (ex) || ex is ArgumentException)) {
				stop.ThrowIfCancellationRequested ();
				Trace.TraceWarning ("BIMI lookup failed ({0}).", ex.GetType ().Name);
				return new PhotoResult (null, "Could not check BIMI for this message.");
			}
		}

		Task<PhotoResult> LoadLogoAsync (Uri uri, bool brand, Action<PhotoResult> preview, CancellationToken stop, Func<bool>? current = null)
		{
			var key = SenderImageCache.LogoKey (uri, brand);
			var name = brand ? "BIMI logo" : "website icon";

			// BIMI already owns a slot for the message check. Never wait for a second slot.
			return logos.GetAsync ((brand, uri.AbsoluteUri), publish => RemotePhotoAsync (key, $"No {name} available.",
				$"Could not load the {name}.", publish, async previous => {
					using var timeout = CancellationTokenSource.CreateLinkedTokenSource (stop);

					timeout.CancelAfter (TimeSpan.FromSeconds (10));
					return await SenderLogos.DownloadImageAsync (RemoteImageDownload.Client, uri, brand, previous, timeout.Token);
				}, stop), preview, brand ? null : photoSlots, current, stop);
		}

		Task<Bitmap> DecodeThumbnailAsync (byte[] png, CancellationToken stop)
		{
			stop.ThrowIfCancellationRequested ();

			if (thumbnails.TryGetValue (png, out var decoded) && (decoded.IsFaulted || decoded.IsCanceled))
				thumbnails.Remove (png);

			return thumbnails.GetValue (png, bytes => Task.Run (() => {
				using var stream = new MemoryStream (bytes, false);

				return new Bitmap (stream);
			}, stop));
		}

		static bool IsThumbnailError (Exception ex)
		{
			return ex is IOException or InvalidDataException or ArgumentException or COMException or FormatException or NotSupportedException;
		}

		async Task<PhotoResult> RemotePhotoAsync (SenderImageCache.Key key, string missing, string failure,
			Action<PhotoResult> publish, Func<SenderImage?, Task<SenderImage>> fetch, CancellationToken stop)
		{
			PhotoResult? interim = null;
			byte[]? shown = null;
			var found = PhotoSource (key);

			try {
				var (png, failed) = await senderImages.GetAsync (key, async bytes => {
					interim = new PhotoResult (await DecodeThumbnailAsync (bytes, stop), found);
					stop.ThrowIfCancellationRequested ();

					shown = bytes;
					publish (interim);
				}, fetch, stop);

				if (png == null)
					return new PhotoResult (null, failed ? failure : missing) { Missing = !failed };

				if (png == shown && interim != null)
					return interim;

				return new PhotoResult (await DecodeThumbnailAsync (png, stop), found);
			} catch (Exception ex) when (IsThumbnailError (ex)) {
				stop.ThrowIfCancellationRequested ();
				Trace.TraceWarning ("Could not decode sender thumbnail ({0}).", ex.GetType ().Name);
				return new PhotoResult (null, failure) { RefreshFailed = true };
			}
		}

		static async Task<string> RefreshPhotoTokenAsync (PhotoGrant grant, CancellationToken cancellationToken)
		{
			var result = await AccountSignIn.GetPeopleAccessAsync (grant.Book, grant.Account, AccountSignIn.CanRequestDirectoryPhotos (grant.Account), cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			grant.Expires = result.Expires;

			return grant.Token = result.Token;
		}

		static Bitmap? LoadLocalPhoto (SenderPhotoKey key)
		{
			if (AddressSuggestions.ReadLocalPhoto (key) is not { } bytes)
				return null;

			return DecodeContactThumbnail (bytes, 64);
		}

		/// <summary>
		/// Decodes a saved contact picture with its longer edge limited to the requested pixel size.
		/// </summary>
		/// <param name="bytes">The encoded image from the contact record.</param>
		/// <param name="size">The maximum width or height in pixels. Smaller images are not enlarged.</param>
		/// <returns>A new bitmap owned by the caller.</returns>
		/// <exception cref="InvalidDataException">
		/// No image decoder could open the saved photo.
		/// </exception>
		internal static Bitmap DecodeContactThumbnail (byte[] bytes, int size)
		{
			using var stream = new MemoryStream (bytes, false);
			using var codec = SkiaSharp.SKCodec.Create (new MemoryStream (bytes, false));

			if (codec == null)
				throw new InvalidDataException ("Cannot decode the saved contact photo.");

			// Limit the longer edge, including for very tall portraits.
			return codec.Info.Height > codec.Info.Width
				? Bitmap.DecodeToHeight (stream, Math.Min (size, codec.Info.Height), BitmapInterpolationMode.MediumQuality)
				: Bitmap.DecodeToWidth (stream, Math.Min (size, codec.Info.Width), BitmapInterpolationMode.MediumQuality);
		}

		async Task<PhotoResult> LookupPhotoAsync (PhotoGrant? grant, SenderPhotoKey key, Action<PhotoResult> preview, CancellationToken cancellationToken)
		{
			bool providerContact = key.ContactId != null && key.AccountId != Guid.Empty && grant != null;

			if (!providerContact) {
				try {
					var local = await Task.Run (() => LoadLocalPhoto (key), cancellationToken);

					cancellationToken.ThrowIfCancellationRequested ();

					if (local != null)
						return new PhotoResult (local, "Photo from Local Contacts.");
				} catch (Exception ex) when (ex is not OperationCanceledException && (MailWindow.IsConnectionError (ex) || ex is COMException or ArgumentException)) {
					Trace.TraceWarning ("Local contact photo lookup failed ({0}).", ex.GetType ().Name);
					return new PhotoResult (null, "Could not read the local contact photo.");
				}

				if (key.ContactId != null && key.AccountId == Guid.Empty || key.Address.Length == 0)
					return new PhotoResult (null, "No local contact photo.");
			}

			if (grant == null)
				return new PhotoResult (null, "No local contact photo.");

			var cacheKey = ProviderKey (grant, key);
			var result = await RemotePhotoAsync (cacheKey, $"{cacheKey.Source} has no matching photo.",
				$"{cacheKey.Source} photo lookup failed. If permissions are missing, reconnect this mailbox in Mail.",
				preview, _ => FetchProviderPhotoAsync (grant, key, cancellationToken), cancellationToken);

			if (providerContact && result.Source == null && key.Address.Length > 0)
				return await LookupPhotoAsync (grant, key with { ContactId = null }, preview, cancellationToken);

			return result;
		}

		static async Task<SenderImage> FetchProviderPhotoAsync (PhotoGrant grant, SenderPhotoKey key, CancellationToken stop)
		{
			var token = grant.Token;

			if (token == null || grant.Expires <= DateTimeOffset.UtcNow.AddMinutes (1)) {
				if (grant.Refresh == null || grant.Refresh.IsCompleted)
					grant.Refresh = RefreshPhotoTokenAsync (grant, stop);

				token = await grant.Refresh;
			}

			var bytes = key.ContactId != null
				? await ProviderPhotoApi.ReadContactPhotoAsync (grant.Account.Provider, key.ContactId, token, stop)
				: await ProviderPhotoApi.FetchAsync (grant.Account.Provider, key.Address, token, AccountSignIn.CanRequestDirectoryPhotos (grant.Account), stop);

			return new SenderImage (bytes == null ? null : await Task.Run (() => EncodePortrait (bytes), stop));
		}

		static byte[] EncodePortrait (byte[] bytes)
		{
			using var photo = DecodeContactThumbnail (bytes, 64);
			using var stream = new MemoryStream ();

			photo.Save (stream, PngBitmapEncoderOptions.Default);
			return stream.ToArray ();
		}

		Task<PhotoResult> LoadPhotoAsync (string address, Action<PhotoResult> preview, CancellationToken stop)
		{
			var key = GravatarKey (address);

			return RemotePhotoAsync (key, "Gravatar has no G-rated photo for this address.",
				"Could not download or display the Gravatar photo.", preview, previous => FetchPhotoAsync (key.Hash, previous, stop), stop);
		}

		static async Task<SenderImage> FetchPhotoAsync (string hash, SenderImage? previous, CancellationToken stop)
		{
			var uri = new Uri (gravatar.BaseAddress!, $"{hash}?s=64&d=404&r=g");
			using var request = new HttpRequestMessage (HttpMethod.Get, uri);
			bool conditional = previous?.Revalidate (request) == true;
			using var response = await gravatar.SendAsync (request, stop).ConfigureAwait (false);

			if (conditional && response.StatusCode == HttpStatusCode.NotModified)
				return previous!;

			if (response.StatusCode == HttpStatusCode.NotFound)
				return new SenderImage (null);

			response.EnsureSuccessStatusCode ();

			if (response.Content.Headers.ContentType?.MediaType?.StartsWith ("image/", StringComparison.OrdinalIgnoreCase) != true)
				throw new InvalidDataException ("Expected an image from Gravatar.");

			var bytes = await response.Content.ReadAsByteArrayAsync (stop).ConfigureAwait (false);

			return SenderImage.FromResponse (await Task.Run (() => EncodePortrait (bytes), stop).ConfigureAwait (false), uri, response);
		}
	}
}
