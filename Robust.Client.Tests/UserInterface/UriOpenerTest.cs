using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client.UserInterface;

namespace Robust.Client.Tests.UserInterface;

[TestFixture]
public sealed class UriOpenerTest
{
    private sealed class RecordingOpener : UriOpenerBase
    {
        public readonly TaskCompletionSource<string> Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void DoOpen(string url) => Opened.SetResult(url);
    }

    [TestCase("http://example.org/a%20b")]
    [TestCase("https://example.org/a%20b?q=1#section")]
    public async Task OpensEscapedAbsoluteUrl(string url)
    {
        var opener = new RecordingOpener();
        opener.OpenUri(new Uri(url));
        Assert.That(await opener.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(url));
    }

    [TestCase("relative/path")]
    [TestCase("ftp://example.org/file")]
    public void RejectsUnsupportedUri(string url)
    {
        var opener = new RecordingOpener();
        Assert.Throws<ArgumentException>(() => opener.OpenUri(new Uri(url, UriKind.RelativeOrAbsolute)));
        Assert.That(opener.Opened.Task.IsCompleted, Is.False);
    }
}
