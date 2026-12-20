using VDF.Core;

namespace VDF.Core.Tests;

public class MetadataRecalculationTests {

	[Fact]
	public async Task RecalculateMissingMetadata_FlagsOfflineFilesAndSkipsEntriesWithMetadata() {
		var missing = new FileEntry {
			Path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "offline.mp4"),
		};
		var available = new FileEntry {
			Path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "cached.mp4"),
			mediaInfo = new MediaInfo { Streams = Array.Empty<MediaInfo.StreamInfo>() },
		};
		var engine = new ScanEngine();

		var (recalculated, failed) = await engine.RecalculateMissingMetadataAsync(new[] { missing, available });

		Assert.Equal(0, recalculated);
		Assert.Equal(1, failed);
		Assert.True(missing.Flags.Any(EntryFlags.MetadataError));
		Assert.False(available.Flags.Any(EntryFlags.MetadataError));
	}
}
