// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using MimeKit;
using NUnit.Framework;
using SkiaSharp;

namespace DoodleMail.Desktop.Tests {
	public class MessagePicturesTests
	{
		static readonly MailTypography Typography = new MailTypography (new MailFont ("Inter", 12), new MailFont ("Inter", 11), false, false);
		readonly List<string> requests = new List<string> ();
		Window window = null!;

		[SetUp]
		public void SetUp ()
		{
			requests.Clear ();
			Dispatcher.UIThread.Invoke (() => {
				window = new Window { Width = 600, Height = 400 };
				window.Show ();
			});
		}

		[TearDown]
		public void TearDown ()
		{
			Dispatcher.UIThread.Invoke (window.Close);
		}

		static byte[] Png (int width)
		{
			using var bitmap = new SKBitmap (width, 10);

			bitmap.Erase (SKColors.Red);

			using var data = bitmap.Encode (SKEncodedImageFormat.Png, 100);

			return data.ToArray ();
		}

		sealed class SvgServer : HttpMessageHandler
		{
			/// <summary>
			/// Serves a drawing with a nested remote reference without contacting either host.
			/// </summary>
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				const string drawing = """
					<svg xmlns="http://www.w3.org/2000/svg" width="40" height="10">
					  <rect width="40" height="10" fill="red"/>
					  <image href="https://other.example.test/nested.png" width="1" height="1"/>
					</svg>
					""";

				return Task.FromResult (new HttpResponseMessage (HttpStatusCode.OK) {
					Content = new StringContent (drawing, System.Text.Encoding.UTF8, "image/svg+xml")
				});
			}
		}

		static MimePart Picture (string name, int width)
		{
			return new MimePart ("image", "png") {
				ContentId = name + "@example.test", ContentTransferEncoding = ContentEncoding.Base64, Content = new MimeContent (new MemoryStream (Png (width)))
			};
		}

		static MessageContent Read (MimeEntity body)
		{
			var message = new MimeMessage (new[] { new MailboxAddress ("Ada", "ada@example.test") }, new[] { new MailboxAddress ("Me", "me@example.test") }, "Pictures & more", body);
			using var stream = new MemoryStream ();

			message.WriteTo (stream);
			stream.Position = 0;
			return MessageContent.Read (stream, CancellationToken.None);
		}

		static MessageContent ReadHtml (string html)
		{
			return Read (new TextPart ("html") { Text = html });
		}

		Task<ReaderImage> Download (Uri uri, Func<string, bool>? isTrusted, CancellationToken cancellationToken)
		{
			requests.Add ($"{uri.Host}{uri.AbsolutePath} {(isTrusted == null ? "approved" : isTrusted (uri.IdnHost) ? "trusted" : "revoked")}");

			return uri.AbsolutePath switch {
				"/missing.png" => Task.FromException<ReaderImage> (new HttpRequestException (null, null, HttpStatusCode.NotFound)),
				"/slow.png" => Task.FromException<ReaderImage> (new TaskCanceledException ()),
				"/large.png" => Task.FromResult (new ReaderImage ("image/png", new byte[MessagePictures.MaxBytes])),
				_ => Task.FromResult (new ReaderImage ("image/png", Png (40)))
			};
		}

		async Task<MessageBodyView> ShowAsync (MessageContent content, MessagePictures pictures)
		{
			var body = new MessageBodyView (content.Html, content.IsPlainText, pictures, Typography);

			window.Content = body;
			window.UpdateLayout ();
			Assert.That (await body.LoadAsync (), Is.True);
			return body;
		}

		static async Task WaitAsync (MessageBodyView body)
		{
			Dispatcher.UIThread.RunJobs ();

			for (int i = 0; i < 300 && body.Viewer.IsLoadingResources; i++)
				await Task.Delay (10);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (body.Viewer.IsLoadingResources, Is.False);
		}

		[AvaloniaTest]
		public async Task EmbeddedPicturesAreCompleteWhenTheMessageAppears ()
		{
			var inner = new MultipartRelated {
				new TextPart ("html") { Text = "<!doctype html><style>body{margin:0}img{display:block}</style><img src='cid:one@example.test'><img src='CID:two%40example.test'><img src='pic/three.png'><img src='cid:none' alt=''>" },
				Picture ("one", 30), Picture ("text", 5)
			};
			var located = Picture ("three", 90);

			located.ContentLocation = new Uri ("pic/three.png", UriKind.Relative);

			var content = Read (new MultipartRelated { inner, Picture ("two", 60), Picture ("one", 500), located });
			var body = await ShowAsync (content, new MessagePictures (content.Pictures, _ => false, Download));

			Assert.That (body.Viewer.IsLoadingResources, Is.False);
			// The innermost part with the name counts. The unknown picture has an empty text and takes no place.
			Assert.That (body.Viewer.DesiredSize.Height, Is.EqualTo (30));
			Assert.That (content.Pictures.Find ("cid:one@example.test")!.Bytes, Is.EqualTo (Png (30)));
			Assert.That (content.Pictures.Find ("cid:two%40example.test")!.Bytes, Is.EqualTo (Png (60)));
			Assert.That (content.Pictures.Find ("pic/three.png")!.Bytes, Is.EqualTo (Png (90)));
			Assert.That (content.Pictures.Find ("cid:none"), Is.Null);
			Assert.That (content.Attachments, Is.Empty);
			Assert.That (requests, Is.Empty);
			Assert.That (body.Pictures.CanDownload, Is.False);
		}

		[AvaloniaTest]
		public async Task OnlyApprovedOrTrustedPicturesAreRequested ()
		{
			const string html = "<style>@import 'https://style.example.test/a.css';@font-face{font-family:x;src:url(https://font.example.test/a.woff)}div{height:10px;background:url(https://a.example.test/back.png)}p{font-family:x}</style>" +
				"<link rel=stylesheet href='https://style.example.test/b.css'><div></div><p>Text</p><img src='https://a.example.test/one.png'><img src='https://b.example.test/two.png'>" +
				"<img src='http://user:pass@c.example.test/x.png'><img src='http://192.168.0.1/x.png'><img src='https://c.example.test:8080/x.png'><img src='file:///etc/x.png'>";
			var content = ReadHtml (html);
			var pictures = new MessagePictures (content.Pictures, host => host == "a.example.test", Download);
			var body = await ShowAsync (content, pictures);

			// Trusted pictures wait for the message to become visible, and are not offered for a download meanwhile.
			Assert.That (requests, Is.Empty);
			Assert.That (pictures.PermissionOptions (new HashSet<string> ()), Is.EqualTo (new[] { "a.example.test", "b.example.test", "*.example.test" }));
			Assert.That (pictures.CanDownload, Is.True);

			body.StartPictures ();
			await WaitAsync (body);
			Assert.That (requests, Is.EquivalentTo (new[] { "a.example.test/back.png trusted", "a.example.test/one.png trusted" }));
			Assert.That (pictures.CanDownload, Is.True);
			Assert.That (pictures.Status, Is.Empty);

			requests.Clear ();
			body.DownloadPictures ();
			await WaitAsync (body);
			Assert.That (requests, Is.EqualTo (new[] { "b.example.test/two.png approved" }));
			Assert.That (pictures.CanDownload, Is.False);
			Assert.That (pictures.Find ("https://b.example.test/two.png")!.Bytes, Is.EqualTo (Png (40)));
		}

		[AvaloniaTest]
		public async Task ApprovalDuringAnAutomaticDownloadRetriesItsFailure ()
		{
			var content = ReadHtml ("<img src='https://a.example.test/one.png'><img src='https://b.example.test/two.png'>");
			var pending = new TaskCompletionSource<ReaderImage> ();
			var pictures = new MessagePictures (content.Pictures, host => host == "a.example.test", (uri, trusted, token) =>
				trusted != null ? pending.Task : Download (uri, trusted, token));
			var body = await ShowAsync (content, pictures);

			body.StartPictures ();
			Dispatcher.UIThread.RunJobs ();
			Assert.That (body.Viewer.IsLoadingResources, Is.True);

			body.DownloadPictures ();
			pending.SetException (new HttpRequestException ());
			await WaitAsync (body);

			Assert.That (requests, Is.EquivalentTo (new[] { "a.example.test/one.png approved", "b.example.test/two.png approved" }));
			Assert.That (pictures.Status, Is.Empty);
		}

		[AvaloniaTest]
		public async Task BlockedPicturesKeepTheirPlace ()
		{
			var content = ReadHtml ("<!doctype html><style>body{margin:0}img{display:block}</style>" +
				"<img src='https://a.example.test/one.png' width=40 height=10 alt='A long description'><img src='https://a.example.test/missing.png' width=40 height=10 alt=''>");
			var body = await ShowAsync (content, new MessagePictures (content.Pictures, _ => false, Download));

			window.UpdateLayout ();
			Assert.That (body.Viewer.DesiredSize.Height, Is.EqualTo (20));
			Assert.That (requests, Is.Empty);

			body.DownloadPictures ();
			await WaitAsync (body);
			Assert.That (body.Viewer.DesiredSize.Height, Is.EqualTo (20));
			Assert.That (requests, Has.Count.EqualTo (2));
		}

		[AvaloniaTest]
		public async Task ApprovedSvgRendersWithoutFetchingNestedImages ()
		{
			const string url = "https://images.example.test/logo.svg?theme=light";
			using var http = new HttpClient (new SvgServer ());
			var content = ReadHtml ($"<style>body{{margin:0}}img{{display:block}}</style><img src='{url}'>");
			var pictures = new MessagePictures (content.Pictures, _ => false, (uri, trusted, token) => {
				requests.Add (uri.AbsoluteUri);
				return RemoteImageDownload.FetchAsync (http, uri, trusted, token);
			});
			var body = await ShowAsync (content, pictures);

			Assert.That (requests, Is.Empty);
			body.DownloadPictures ();
			await WaitAsync (body);

			Assert.That (pictures.Status, Is.Empty);
			Assert.That (requests, Is.EqualTo (new[] { url }));
			Assert.That (body.Viewer.DesiredSize.Height, Is.EqualTo (10));
		}

		[AvaloniaTest]
		public async Task FailedPicturesAreExplainedAndCanBeRetried ()
		{
			var content = ReadHtml ("<img src='https://a.example.test/missing.png'><img src='https://a.example.test/slow.png'><img src='https://a.example.test/large.png'><img src='https://a.example.test/late.png'>");
			var pictures = new MessagePictures (content.Pictures, _ => true, Download);
			var body = await ShowAsync (content, pictures);

			Assert.That (pictures.CanDownload, Is.False);
			body.StartPictures ();
			await WaitAsync (body);
			// The large picture uses up the limit, so the last one is not even requested.
			Assert.That (requests, Has.Count.EqualTo (3));
			Assert.That (pictures.Status, Is.EqualTo ("3 remote images could not be loaded: 24 MiB per-message image limit reached; HTTP 404; request timed out."));
			Assert.That (pictures.CanDownload, Is.True);

			body.DownloadPictures ();
			await WaitAsync (body);
			Assert.That (pictures.CanDownload, Is.False);
			Assert.That (pictures.Status, Does.StartWith ("3 remote images"));
			pictures.ReportProblem ("Cannot save");
			Assert.That (pictures.Status, Is.EqualTo ("Cannot save"));
		}

		/// <summary>
		/// An approved message is complete when it appears again, without a banner or a connection. Only its failed picture is requested again.
		/// </summary>
		[AvaloniaTest]
		public async Task ApprovedMessageKeepsItsPictures ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var content = ReadHtml ("<!doctype html><style>body{margin:0}img{display:block}</style>" +
					"<img src='https://a.example.test/one.png'><img src='https://b.example.test/two.png'><img src='https://b.example.test/missing.png' alt=''>");
				var key = MessageImageCache.MessageKey (null, content.Headers.MessageId, content.Authored!);
				var body = await ShowAsync (content, new MessagePictures (content.Pictures, _ => false, Download, new MessageImageCache (root.FullName, 1 << 30), key));

				body.StartPictures ();
				Assert.That (requests, Is.Empty);
				body.DownloadPictures ();
				await WaitAsync (body);
				Assert.That (requests, Has.Count.EqualTo (3));
				body.Close ();
				requests.Clear ();

				var cache = new MessageImageCache (root.FullName, 1 << 30);
				var pictures = new MessagePictures (content.Pictures, _ => false, Download, cache, key);

				for (int i = 0; i < 300 && (await cache.ReadAsync (key))?.Images.Count != 2; i++)
					await Task.Delay (10);

				body = await ShowAsync (content, pictures);
				Assert.That (requests, Is.Empty);
				Assert.That (pictures.CanDownload, Is.False);
				Assert.That (pictures.Find ("https://b.example.test/two.png")!.Bytes, Is.EqualTo (Png (40)));
				Assert.That (body.Viewer.DesiredSize.Height, Is.GreaterThanOrEqualTo (20));

				body.StartPictures ();
				await WaitAsync (body);
				Assert.That (requests, Is.EqualTo (new[] { "b.example.test/missing.png approved" }));
				Assert.That (pictures.Status, Is.EqualTo ("1 remote image could not be loaded: HTTP 404."));
			} finally {
				window.Content = null;
				root.Delete (true);
			}
		}

		/// <summary>
		/// A stored picture from an allowed host needs no connection, but is blocked again when the user removes the permission.
		/// An approved message downloads its pictures again after the cache has removed them.
		/// </summary>
		[AvaloniaTest]
		public async Task StoredPicturesStillNeedPermission ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				var content = ReadHtml ("<img src='https://a.example.test/one.png'>");
				var key = MessageImageCache.MessageKey (null, content.Headers.MessageId, content.Authored!);
				var cache = new MessageImageCache (root.FullName, 1 << 30);

				await cache.SaveAsync (key, new Uri ("https://a.example.test/one.png"), new ReaderImage ("image/png", Png (40)));

				var trusted = new MessagePictures (content.Pictures, _ => true, Download, cache, key);
				var body = await ShowAsync (content, trusted);

				body.StartPictures ();
				await WaitAsync (body);
				Assert.That (requests, Is.Empty);
				Assert.That (trusted.Find ("https://a.example.test/one.png"), Is.Not.Null);

				var blocked = new MessagePictures (content.Pictures, _ => false, Download, cache, key);

				body = await ShowAsync (content, blocked);
				body.StartPictures ();
				await WaitAsync (body);
				Assert.That (blocked.CanDownload, Is.True);
				Assert.That (blocked.Find ("https://a.example.test/one.png"), Is.Null);
				body.DownloadPictures ();
				await WaitAsync (body);
				Assert.That (requests, Is.Empty);
				Assert.That (blocked.Find ("https://a.example.test/one.png"), Is.Not.Null);

				await cache.ClearAsync ();
				await cache.ApproveAsync (key);

				var removed = new MessagePictures (content.Pictures, _ => false, Download, cache, key);

				body = await ShowAsync (content, removed);
				Assert.That (requests, Is.Empty);
				Assert.That (removed.CanDownload, Is.False);
				body.StartPictures ();
				await WaitAsync (body);
				Assert.That (requests, Is.EqualTo (new[] { "a.example.test/one.png approved" }));
			} finally {
				window.Content = null;
				root.Delete (true);
			}
		}

		[AvaloniaTest]
		public async Task NumberOfRemotePicturesIsLimited ()
		{
			var content = ReadHtml (string.Concat (Enumerable.Range (0, 100).Select (i => $"<img src='https://a.example.test/{i}.png'>")));
			var pictures = new MessagePictures (content.Pictures, _ => false, Download);
			var body = await ShowAsync (content, pictures);

			body.DownloadPictures ();
			await WaitAsync (body);
			Assert.That (requests, Has.Count.EqualTo (MessagePictures.MaxRemotePictures));
		}

		[AvaloniaTest]
		public async Task PrintedMessageContainsOnlyVisiblePictures ()
		{
			const string html = "<style>img{display:block}</style><script>x()</script><iframe src='https://a.example.test/'></iframe>" +
				"<img src='https://a.example.test/one.png'><img src='https://b.example.test/two.png' alt='Two'><img src='cid:one@example.test'><img src='cid:none'>";
			var content = Read (new MultipartRelated { new TextPart ("html") { Text = html }, Picture ("one", 30) });
			var pictures = new MessagePictures (content.Pictures, host => host == "a.example.test", Download);
			var body = await ShowAsync (content, pictures);

			body.StartPictures ();
			await WaitAsync (body);
			requests.Clear ();

			var pages = await body.Viewer.Paginate ();

			// The rows of the two pictures that the reader shows, and nothing of the blocked one
			Assert.That (pages.PageSizes, Has.Length.EqualTo (1));
			Assert.That (PrintedPixels.CountByRow (pages, 0, (red, green, blue) => red > 200 && green < 50 && blue < 50).Where (count => count != 0),
				Is.EqualTo (Enumerable.Repeat (40, 10).Concat (Enumerable.Repeat (30, 10))));
			Assert.That (requests, Is.Empty);
		}
	}
}
