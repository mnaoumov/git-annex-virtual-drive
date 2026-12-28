namespace GitAnnexVirtualDrive.Tests;

public sealed class ContentReaderTests : IDisposable
{
    private const int PARALLEL_READS = 32;
    private const int LARGE = (3 * ContentReader.BLOCK_SIZE) + 12345;
    private readonly TestStore store = new();
    private readonly Repository repository;
    private readonly ContentReader reader;

    public ContentReaderTests()
    {
        repository = new Repository(store.GetSettings().Repository);
        reader = new ContentReader(store.GetSettings().Content, repository);
    }

    [Fact]
    public async Task ReadsAnyPartAcrossBlocks()
    {
        var content = TestStore.GetContent(LARGE);
        var key = TestStore.GetKey(content);
        TestStore.WriteObject(store.RemoteObjects, key, content);
        foreach (var (offset, length) in new[] { (0, 10), (ContentReader.BLOCK_SIZE - 5, 10), (100, LARGE), (LARGE - 3, 100) })
        {
            var expected = content.AsSpan(offset, Math.Min(length, LARGE - offset)).ToArray();
            Assert.Equal(expected, await reader.ReadRemoteAsync(key, LARGE, offset, length));
        }
    }

    [Fact]
    public async Task ManyReadsOfOneBlockLoadItOnce()
    {
        var content = TestStore.GetContent(ContentReader.BLOCK_SIZE);
        var key = TestStore.GetKey(content);
        TestStore.WriteObject(store.RemoteObjects, key, content);
        var reads = Enumerable.Range(0, PARALLEL_READS).Select(index => Task.Run(() => reader.ReadRemoteAsync(key, content.Length, index, 1)));
        var results = await Task.WhenAll(reads);
        Assert.Equal(content.Take(PARALLEL_READS), results.Select(static result => result[0]));
        Assert.Equal(content.Length, reader.RemoteBytes);
    }

    [Fact]
    public async Task AMissingObjectFailsAloneAndCanComeLater()
    {
        var content = TestStore.GetContent(100);
        var key = TestStore.GetKey(content);
        await Assert.ThrowsAnyAsync<IOException>(() => reader.ReadRemoteAsync(key, 100, 0, 100));
        Assert.False(reader.IsRemotePaused);
        TestStore.WriteObject(store.RemoteObjects, key, content);
        Assert.Equal(content, await reader.ReadRemoteAsync(key, 100, 0, 100));
    }

    [Fact]
    public async Task AShortObjectIsAnError()
    {
        var key = TestStore.GetKey(TestStore.GetContent(100));
        TestStore.WriteObject(store.RemoteObjects, key, new byte[10]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadRemoteAsync(key, 100, 0, 100));
    }

    [Fact]
    public void OpensAnObjectOnThisMachineUnlessItWasChangedInPlace()
    {
        var content = TestStore.GetContent(100);
        var key = TestStore.GetKey(content);
        var path = TestStore.WriteObject(store.LocalObjects, key, content);
        Assert.True(reader.ScanLocal());
        Assert.False(reader.ScanLocal());
        using (var handle = reader.OpenLocal(key, 100))
        {
            Assert.NotNull(handle);
        }

        Assert.Null(reader.OpenLocal(key, 99));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(1));
        Assert.Null(reader.OpenLocal(key, 100));
    }

    public void Dispose()
    {
        repository.Dispose();
        store.Dispose();
    }
}
