// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using SkiaSharp;

namespace DoodleMail.Desktop.Tests {
	public class SenderPhotoCacheTests
	{
		sealed class Clock : TimeProvider
		{
			internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;

			/// <summary>
			/// Gets the simulated time of the next cache operation.
			/// </summary>
			public override DateTimeOffset GetUtcNow () => Now;
		}

		static WriteableBitmap Image () => new WriteableBitmap (new PixelSize (8, 8), new Vector (96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

		/// <summary>
		/// One favicon updates all matching pending rows without sharing BIMI authorization or overriding a contact.
		/// </summary>
		[AvaloniaTest]
		public async Task PendingRowsPreviewTheSameFaviconTogether ()
		{
			var logos = new App.PhotoCache<(bool Bimi, string Url)> ();
			var key = (false, SenderLogos.Favicon ("example.org").AbsoluteUri);
			var pending = new TaskCompletionSource<App.PhotoResult> ();
			var refresh = new TaskCompletionSource<App.PhotoResult> ();
			using var stale = Image ();
			using var icon = Image ();
			using var contact = Image ();
			var shown = new Bitmap?[12];
			var rows = Enumerable.Range (0, shown.Length).Select (i =>
				logos.PreviewWhileWaitingAsync (key, pending.Task, photo => shown[i] = photo.Source)).ToArray ();

			await logos.GetAsync ((true, key.Item2), _ => Task.FromResult (new App.PhotoResult (icon, "brand")), _ => { });
			await logos.GetAsync ((false, SenderLogos.Favicon ("other.org").AbsoluteUri), _ => Task.FromResult (new App.PhotoResult (icon, "other")), _ => { });
			Assert.That (shown, Is.All.Null);

			var download = logos.GetAsync (key, publish => {
				publish (new App.PhotoResult (stale, "stale"));
				return refresh.Task;
			}, _ => { });

			Assert.That (shown, Is.All.SameAs (stale));
			refresh.SetResult (new App.PhotoResult (icon, "favicon"));
			await download;
			Assert.That (shown, Is.All.SameAs (icon));

			var portrait = new App.PhotoResult (contact, "contact");

			pending.SetResult (portrait);
			Assert.That (await Task.WhenAll (rows), Is.All.SameAs (portrait));
		}

		/// <summary>
		/// Recycled rows cannot cancel another subscriber or cause an abandoned lookup to run.
		/// </summary>
		[AvaloniaTest]
		public async Task QueuedLoadsShareOneSlotAndRecheckAllSubscribers ()
		{
			var cache = new App.PhotoCache<string> ();
			using var slots = new SemaphoreSlim (0, 1);
			using var icon = Image ();
			var result = new App.PhotoResult (icon, "favicon");
			bool visible = true;
			var first = cache.GetAsync ("example.org", _ => Task.FromResult (result), _ => { }, slots, () => visible);
			var other = cache.GetAsync ("other.org", _ => throw new AssertionException ("Abandoned lookup"), _ => { }, slots, () => visible);
			var shared = cache.GetAsync ("example.org", _ => throw new AssertionException ("Duplicate lookup"), _ => { }, slots, () => true);

			Assert.That (first.IsCompleted, Is.False);
			Assert.That (shared, Is.SameAs (first));
			visible = false;
			slots.Release ();

			Assert.That (await shared, Is.SameAs (result));
			await other;
			Assert.That (await cache.GetAsync ("other.org", _ => Task.FromResult (result), _ => { }, slots, () => true), Is.SameAs (result));
		}

		/// <summary>
		/// A cached parent favicon remains eligible for preview while the exact host is rechecked.
		/// </summary>
		[AvaloniaTest]
		public async Task ConfirmedMissRemainsAvailableDuringFaviconRefresh ()
		{
			var clock = new Clock ();
			var cache = new App.PhotoCache<string> (clock);
			var pending = new TaskCompletionSource<App.PhotoResult> ();
			using var icon = Image ();

			await cache.GetAsync ("mail.example.org", _ => Task.FromResult (new App.PhotoResult (null, "missing") { Missing = true }), _ => { });
			clock.Now = clock.Now.AddHours (1);
			var refresh = cache.GetAsync ("mail.example.org", _ => pending.Task, _ => { });

			Assert.That (cache.IsMissing ("mail.example.org"), Is.True);
			Assert.That (cache.CachedImage ("mail.example.org"), Is.Null);
			pending.SetResult (new App.PhotoResult (icon, "exact icon"));
			await refresh;
			Assert.That (cache.IsMissing ("mail.example.org"), Is.False);
			Assert.That (cache.CachedImage ("mail.example.org")?.Source, Is.SameAs (icon));
		}

		/// <summary>
		/// Expiry allows one new download without making the previous icon disappear from recycled rows.
		/// </summary>
		[AvaloniaTest]
		public async Task ExpiredArtworkRemainsAvailableUntilTheSharedRefreshCompletes ()
		{
			var clock = new Clock ();
			var cache = new App.PhotoCache<string> (clock);
			using var first = Image ();
			using var next = Image ();
			var pending = new TaskCompletionSource<App.PhotoResult> ();
			var original = await cache.GetAsync ("example.org", _ => Task.FromResult (new App.PhotoResult (first, "icon")), _ => { });

			clock.Now = clock.Now.AddMinutes (16);
			Assert.That (cache.CachedImage ("example.org"), Is.SameAs (original));
			var refresh = cache.GetAsync ("example.org", _ => pending.Task, _ => { });
			App.PhotoResult? preview = null;

			Assert.That (cache.GetAsync ("example.org", _ => throw new AssertionException ("Duplicate refresh"), photo => preview = photo), Is.SameAs (refresh));
			Assert.That (preview, Is.SameAs (original));
			Assert.That (cache.CachedImage ("example.org"), Is.SameAs (original));
			Assert.That (cache.FindImage (host => host == "example.org"), Is.SameAs (first));
			Assert.That (cache.CachedImage ("example.net"), Is.Null);

			pending.SetResult (new App.PhotoResult (next, "new icon"));
			await refresh;
			Assert.That (cache.CachedImage ("example.org")?.Source, Is.SameAs (next));
		}

		/// <summary>
		/// A download failure keeps the prior image, but a negative BIMI verdict withdraws it.
		/// </summary>
		[AvaloniaTest]
		public async Task FailedDownloadAndLossOfEligibilityAreDistinct ()
		{
			var clock = new Clock ();
			var cache = new App.PhotoCache<Guid> (clock);
			var message = Guid.NewGuid ();
			using var logo = Image ();
			var original = await cache.GetAsync (message, _ => Task.FromResult (new App.PhotoResult (logo, "verified")), _ => { });

			clock.Now = clock.Now.AddHours (1);
			var fallback = await cache.GetAsync (message, _ => Task.FromResult (new App.PhotoResult (null, "offline") { RefreshFailed = true }), _ => { });

			Assert.That (fallback, Is.SameAs (original));
			Assert.That (cache.CachedImage (Guid.NewGuid ()), Is.Null);
			clock.Now = clock.Now.AddHours (1);
			await cache.GetAsync (message, _ => Task.FromResult (new App.PhotoResult (null, "ineligible")), _ => { });
			Assert.That (cache.CachedImage (message), Is.Null);
		}

		/// <summary>
		/// A permission change discards even a refresh that finishes after the cache was cleared.
		/// </summary>
		[AvaloniaTest]
		public async Task ClearingPermissionsDiscardsExpiredAndPendingImages ()
		{
			var clock = new Clock ();
			var cache = new App.PhotoCache<string> (clock);
			using var image = Image ();
			var pending = new TaskCompletionSource<App.PhotoResult> ();
			var original = await cache.GetAsync ("example.org", _ => Task.FromResult (new App.PhotoResult (image, "icon")), _ => { });

			clock.Now = clock.Now.AddHours (1);
			var refresh = cache.GetAsync ("example.org", _ => pending.Task, _ => { });

			cache.Clear ();
			Assert.That (cache.CachedImage ("example.org"), Is.Null);
			pending.SetResult (original);
			await refresh;
			Assert.That (cache.CachedImage ("example.org"), Is.Null);
		}

		static byte[] Thumbnail (SKColor color)
		{
			using var bitmap = new SKBitmap (64, 64);

			bitmap.Erase (color);
			using var png = bitmap.Encode (SKEncodedImageFormat.Png, 100);

			return png.ToArray ();
		}

		static Task UnexpectedPreview (byte[] png) => throw new AssertionException ("Unexpected stale thumbnail.");
		static Task<SenderImage> UnexpectedFetch (SenderImage? previous) => throw new AssertionException ("Unexpected download.");

		/// <summary>
		/// Badges share a disk favicon while all lookup slots are busy. BIMI artwork at the same URL
		/// is not eligible, and a photo session change cancels the pending lookups.
		/// </summary>
		[AvaloniaTest]
		public async Task BusyLookupSlotsDoNotDelayCachedFavicons ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var cache = new SenderImageCache (root.FullName);
			var url = SenderLogos.Favicon ("example.org");
			using var slots = new SemaphoreSlim (0, 4);
			var app = new App (new SenderImageCache (root.FullName), slots, (true, true, true));
			var previews = Enumerable.Range (0, 12).Select (_ => new TaskCompletionSource<App.PhotoResult> ()).ToArray ();

			try {
				await cache.GetAsync (SenderImageCache.LogoKey (url, true), UnexpectedPreview, _ => Task.FromResult (new SenderImage (Thumbnail (SKColors.Blue))), default);
				await cache.GetAsync (SenderImageCache.LogoKey (url, false), UnexpectedPreview, _ => Task.FromResult (new SenderImage (Thumbnail (SKColors.Red))), default);

				var lookups = previews.Select ((preview, i) => app.ReadBadgeAsync (new SenderPhotoKey (null, $"person{i}@example.org", MessageKey: Guid.NewGuid ()),
					() => true, image => preview.TrySetResult (image))).ToArray ();
				var images = await Task.WhenAll (previews.Select (preview => preview.Task)).WaitAsync (TimeSpan.FromSeconds (5));

				Assert.That (lookups.All (lookup => !lookup.IsCompleted), Is.True);
				Assert.That (images[0].Source, Is.Not.Null);
				Assert.That (images.Select (image => image.Source), Is.All.SameAs (images[0].Source));
				Assert.That (images.Select (image => image.Status), Is.All.StartsWith ("Website icon"));

				app.RestartPhotos ();
				Assert.That (await Task.WhenAll (lookups), Is.All.Null);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A new provider portrait takes precedence over an icon until the account is removed.
		/// A preview of expired artwork does not extend its refresh deadline.
		/// </summary>
		[Test]
		public async Task DiskPreviewRespectsProviderChangesAndIconExpiry ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var clock = new Clock ();
			var cache = new SenderImageCache (root.FullName, clock);
			var account = Guid.NewGuid ();
			var provider = new SenderImageCache.Key ("Google People", SenderImage.Hash ("sender"), account);
			var icon = new SenderImageCache.Key ("favicon", SenderImage.Hash ("example.org"));
			var image = new SenderImage (Thumbnail (SKColors.Red));

			try {
				await cache.GetAsync (icon, UnexpectedPreview, _ => Task.FromResult (image), default);
				var preview = await cache.PreviewAsync ([provider, icon], null, default);

				Assert.That (preview?.Png, Is.EqualTo (image.Png));
				Assert.That ((await cache.GetAsync (icon, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.SameAs (preview?.Png));

				var portrait = await cache.GetAsync (provider, UnexpectedPreview, _ => Task.FromResult (new SenderImage (Thumbnail (SKColors.Blue))), default);

				Assert.That ((await cache.PreviewAsync ([provider, icon], null, default))?.Png, Is.EqualTo (portrait.Png));
				await cache.RemoveAsync (account, null);
				clock.Now = clock.Now.AddDays (31);
				Assert.That ((await cache.PreviewAsync ([provider, icon], null, default))?.Png, Is.EqualTo (image.Png));
				Assert.That ((await cache.GetAsync (icon, _ => Task.CompletedTask, _ => Task.FromResult (new SenderImage (null)), default)).Png, Is.Null);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A parent icon can only preview after a confirmed miss, not a cold or failed child lookup.
		/// </summary>
		[Test]
		public async Task DiskPreviewRequiresConfirmedMissBeforeUsingParentIcon ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var cache = new SenderImageCache (root.FullName);
			var parent = SenderImageCache.LogoKey (SenderLogos.Favicon ("example.org"), false);
			var exact = SenderImageCache.LogoKey (SenderLogos.Favicon ("mail.example.org"), false);
			var failed = SenderImageCache.LogoKey (SenderLogos.Favicon ("other.example.org"), false);
			var image = new SenderImage (Thumbnail (SKColors.Red));

			try {
				await cache.GetAsync (parent, UnexpectedPreview, _ => Task.FromResult (image), default);
				Assert.That (await cache.PreviewAsync ([exact], "mail.example.org", default), Is.Null);
				await cache.GetAsync (failed, UnexpectedPreview, _ => throw new HttpRequestException (), default);
				Assert.That (await cache.PreviewAsync ([failed], "other.example.org", default), Is.Null);
				await cache.GetAsync (exact, UnexpectedPreview, _ => Task.FromResult (new SenderImage (null)), default);
				Assert.That ((await cache.PreviewAsync ([exact], "mail.example.org", default))?.Png, Is.EqualTo (image.Png));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Concurrent cache hits share the same thumbnail and defer recency writes until the next insertion.
		/// </summary>
		[Test]
		public async Task CacheHitsDoNotCommitIndividualRecencyUpdates ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var clock = new Clock ();
			var cache = new SenderImageCache (root.FullName, clock);
			var icon = SenderImageCache.LogoKey (SenderLogos.Favicon ("example.org"), false);
			var image = new SenderImage (Thumbnail (SKColors.Red));
			var connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine (root.FullName, "sender-images.db"), Pooling = false };

			try {
				await cache.GetAsync (icon, UnexpectedPreview, _ => Task.FromResult (image), default);
				clock.Now = clock.Now.AddHours (1);
				using var db = new SqliteConnection (connection.ToString ());
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "PRAGMA data_version";
				var version = cmd.ExecuteScalar ();
				var hits = await Task.WhenAll (Enumerable.Range (0, 12).Select (_ => cache.GetAsync (icon, UnexpectedPreview, UnexpectedFetch, default)));

				Assert.That (hits.Select (hit => hit.Png), Is.All.SameAs (hits[0].Png));
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (version));
				await cache.GetAsync (icon with { Hash = SenderImage.Hash ("another") }, UnexpectedPreview, _ => Task.FromResult (image), default);

				cmd.CommandText = "SELECT last_used FROM images WHERE hash=$hash";
				cmd.Parameters.AddWithValue ("$hash", icon.Hash);
				Assert.That (cmd.ExecuteScalar (), Is.EqualTo (clock.Now.UtcTicks));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Reopening the database preserves the thumbnail, its validators and its refresh deadline.
		/// </summary>
		[TestCase ("favicon", 30)]
		[TestCase ("bimi", 30)]
		[TestCase ("gravatar", 7)]
		public async Task StaleThumbnailPrecedesRefreshAndSurvivesAnOutage (string source, int days)
		{
			var root = Directory.CreateTempSubdirectory ();
			var clock = new Clock ();
			var key = new SenderImageCache.Key (source, SenderImage.Hash ("example.org"));
			var original = new SenderImage (Thumbnail (SKColors.Red), key.Hash, "\"one\"", clock.Now);
			var replacement = new SenderImage (Thumbnail (SKColors.Blue));
			var cache = new SenderImageCache (root.FullName, clock);

			try {
				await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (original), default);
				clock.Now = clock.Now.AddDays (days).AddMinutes (-1);
				cache = new SenderImageCache (root.FullName, clock);
				var hit = await cache.GetAsync (key, UnexpectedPreview, UnexpectedFetch, default);

				Assert.That (hit.Png, Is.EqualTo (original.Png));
				clock.Now = clock.Now.AddMinutes (1);
				byte[]? shown = null;
				var offline = await cache.GetAsync (key, png => {
					shown = png;
					return Task.CompletedTask;
				}, previous => {
					Assert.That (shown, Is.EqualTo (original.Png));
					Assert.That (previous!.ETag, Is.EqualTo (original.ETag));
					Assert.That (previous.Modified, Is.EqualTo (original.Modified));
					Assert.That (previous.Resource, Is.EqualTo (original.Resource));
					throw new HttpRequestException ();
				}, default);

				Assert.That (offline.Failed, Is.True);
				Assert.That (offline.Png, Is.SameAs (shown));
				clock.Now = clock.Now.AddMinutes (59);
				Assert.That ((await cache.GetAsync (key, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.EqualTo (original.Png));
				clock.Now = clock.Now.AddMinutes (1);
				await cache.GetAsync (key, _ => Task.CompletedTask, _ => Task.FromResult (replacement), default);
				Assert.That ((await cache.GetAsync (key, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.EqualTo (replacement.Png));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A confirmed miss replaces stale artwork for a day, but a canceled refresh must not replace it.
		/// </summary>
		[Test]
		public async Task CancellationDoesNotTurnAnImageIntoAMiss ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var clock = new Clock ();
			var cache = new SenderImageCache (root.FullName, clock);
			var key = new SenderImageCache.Key ("favicon", SenderImage.Hash ("example.org"));
			var image = new SenderImage (Thumbnail (SKColors.Red));
			using var stop = new CancellationTokenSource ();

			try {
				await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (image), default);
				clock.Now = clock.Now.AddDays (31);
				Assert.CatchAsync<OperationCanceledException> (() => cache.GetAsync (key, _ => Task.CompletedTask, _ => {
					stop.Cancel ();
					return Task.FromResult (new SenderImage (null));
				}, stop.Token));

				await cache.GetAsync (key, _ => Task.CompletedTask, previous => {
					Assert.That (previous?.Png, Is.EqualTo (image.Png));
					return Task.FromResult (new SenderImage (null));
				}, default);
				clock.Now = clock.Now.AddHours (23);
				Assert.That ((await cache.GetAsync (key, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.Null);
				clock.Now = clock.Now.AddHours (1);
				Assert.That ((await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (image), default)).Png, Is.EqualTo (image.Png));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Trimming reclaims pages on disk and keeps a recently read icon ahead of newer unused ones.
		/// </summary>
		[Test]
		public async Task TrimmingFavorsRecentlyReadImages ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var clock = new Clock ();
			var cache = new SenderImageCache (root.FullName, clock);
			var path = Path.Combine (root.FullName, "sender-images.db");
			var first = new SenderImageCache.Key ("favicon", SenderImage.Hash ("first"));
			var second = first with { Hash = SenderImage.Hash ("second") };
			using var bitmap = new SKBitmap (96, 96, SKColorType.Bgra8888, SKAlphaType.Opaque);
			var random = new Random (42);

			try {
				bitmap.Pixels = Enumerable.Range (0, 96 * 96).Select (_ => new SKColor ((uint) random.Next () | 0xff000000)).ToArray ();
				using var data = bitmap.Encode (SKEncodedImageFormat.Png, 100);
				var image = new SenderImage (data.ToArray ());

				await cache.GetAsync (first, UnexpectedPreview, _ => Task.FromResult (image), default);
				await cache.GetAsync (second, UnexpectedPreview, _ => Task.FromResult (image), default);

				long size = 0;
				for (int i = 0; i < 450; i++) {
					clock.Now = clock.Now.AddSeconds (1);
					if (i == 200)
						await cache.GetAsync (first, UnexpectedPreview, UnexpectedFetch, default);

					var key = first with { Hash = SenderImage.Hash ($"icon-{i}") };
					await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (image), default);
					var current = new FileInfo (path).Length;

					if (current < size) {
						Assert.That (current, Is.LessThanOrEqualTo (8 * 1024 * 1024));
						break;
					}

					Assert.That (current, Is.LessThanOrEqualTo (10 * 1024 * 1024));
					size = current;
				}

				Assert.That ((await cache.GetAsync (first, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.EqualTo (image.Png));
				Assert.That ((await cache.GetAsync (second, UnexpectedPreview, _ => Task.FromResult (new SenderImage (null)), default)).Png, Is.Null);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// An edit invalidates both badge identities, leaving other contacts and accounts alone.
		/// </summary>
		[Test]
		public async Task ProviderEntriesArePrivateToTheirGrant ()
		{
			var root = Directory.CreateTempSubdirectory ();
			var cache = new SenderImageCache (root.FullName);
			var account = Guid.NewGuid ();
			var contact = new SenderImageCache.Key ("Google People", SenderImageCache.ProviderHash ("123", string.Empty), account);
			var address = contact with { Hash = SenderImageCache.ProviderHash (null, "sender@example.org") };
			var other = contact with { Hash = SenderImageCache.ProviderHash ("456", string.Empty) };
			var separate = address with { Account = Guid.NewGuid () };
			var image = new SenderImage (Thumbnail (SKColors.Red));
			var hashes = new HashSet<string> ();

			try {
				foreach (var key in new[] { contact, address, other })
					await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (image), default);
				await cache.GetAsync (separate, UnexpectedPreview, _ => Task.FromResult (new SenderImage (null)), default);

				SenderImageCache.AddContactKeys (hashes, "123", ["Sender@example.org"]);
				await cache.RemoveAsync (account, hashes);
				foreach (var key in new[] { contact, address })
					Assert.That ((await cache.GetAsync (key, UnexpectedPreview, _ => Task.FromResult (new SenderImage (null)), default)).Png, Is.Null);
				Assert.That ((await cache.GetAsync (other, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.EqualTo (image.Png));

				await cache.RemoveAsync (account, null);
				Assert.That ((await cache.GetAsync (other, UnexpectedPreview, _ => Task.FromResult (new SenderImage (null)), default)).Png, Is.Null);
				Assert.That ((await cache.GetAsync (separate, UnexpectedPreview, UnexpectedFetch, default)).Png, Is.Null);
			} finally {
				root.Delete (true);
			}
		}
	}
}
