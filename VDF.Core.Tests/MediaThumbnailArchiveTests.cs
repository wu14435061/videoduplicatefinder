using VDF.Core.Utils;

namespace VDF.Core.Tests;

public sealed class MediaThumbnailArchiveTests : IDisposable {
	readonly string databaseFolder = Path.Combine(Path.GetTempPath(), $"vdf-thumbs-{Guid.NewGuid():N}");

	public MediaThumbnailArchiveTests() => Directory.CreateDirectory(databaseFolder);

	public void Dispose() {
		MediaThumbnailArchive.ForgetOpenStore(databaseFolder);
		try { Directory.Delete(databaseFolder, recursive: true); } catch { }
	}

	[Fact]
	public void StoredFramesSurviveStoreReloadAndAreSharedByMatchingOsHash() {
		var source = new FileEntry {
			_Path = Path.Combine(databaseFolder, "source.mp4"),
			FileSize = 123456,
			OsHash = "existing-os-hash",
			DateModified = DateTime.UnixEpoch,
		};
		var copy = new FileEntry {
			_Path = Path.Combine(databaseFolder, "copy.mp4"),
			FileSize = source.FileSize,
			OsHash = source.OsHash,
			DateModified = DateTime.UnixEpoch.AddDays(1),
		};
		byte[][] expected = [[1, 2, 3], [4, 5]];
		var archive = MediaThumbnailArchive.Open(databaseFolder);

		Assert.True(archive.TryStore(source, 2, 256, 75, expected));
		Assert.False(archive.TryStore(copy, 2, 256, 75, expected));
		Assert.True(File.Exists(Path.Combine(databaseFolder, "thumbnails", "thumbs.pack")));
		Assert.True(File.Exists(Path.Combine(databaseFolder, "thumbnails", "thumbs.idx")));

		MediaThumbnailArchive.ForgetOpenStore(databaseFolder);
		var reopened = MediaThumbnailArchive.Open(databaseFolder);
		Assert.True(reopened.TryGet(copy, 2, 256, 75, out byte[][] actual, out string? sourcePath));
		Assert.Equal(expected, actual);
		Assert.Equal(source.Path, sourcePath);
		Assert.True(reopened.Contains(source, 2, 256, 75));
	}

	[Fact]
	public void MissingOsHashKeepsArchiveEntriesPathSpecific() {
		var first = new FileEntry {
			_Path = Path.Combine(databaseFolder, "first.mp4"),
			FileSize = 20,
			DateModified = DateTime.UnixEpoch,
		};
		var second = new FileEntry {
			_Path = Path.Combine(databaseFolder, "second.mp4"),
			FileSize = first.FileSize,
			DateModified = first.DateModified,
		};
		Assert.NotEqual(
			MediaThumbnailArchive.BuildKey(first, 3, 256, 75),
			MediaThumbnailArchive.BuildKey(second, 3, 256, 75));
	}
}
