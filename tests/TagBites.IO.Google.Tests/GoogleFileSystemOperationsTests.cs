using System.Net;
using System.Reflection;
using Google;
using Google.Api.Gax;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Storage.v1.Data;
using Google.Apis.Upload;
using Google.Cloud.Storage.V1;
using Xunit;
using Object = Google.Apis.Storage.v1.Data.Object;

namespace TagBites.IO.Google.Tests;

public class GoogleFileSystemOperationsTests
{
    private readonly FakeStorageClient _storage = new();
    private readonly FileSystem _fileSystem;

    public GoogleFileSystemOperationsTests()
    {
        var operations = new GoogleFileSystemOperations(GoogleCredential.FromAccessToken("test-token"), "documents");
        typeof(GoogleFileSystemOperations).GetField("_storageClient", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(operations, _storage);

        _fileSystem = new FileSystem(operations);
    }


    [Fact]
    public void Exists_DirectoryNameWithDot_IsTrue()
    {
        _storage.Add("v1.2/", "v1.2/notes.txt");

        Assert.True(_fileSystem.GetDirectory("/v1.2").Exists);
        Assert.IsType<DirectoryLink>(_fileSystem.GetExisting("/v1.2"));
        Assert.False(_fileSystem.GetFile("/notes.txt").Exists);
    }

    [Fact]
    public void Delete_DirectoryNameWithDot_DeletesItsObjects()
    {
        _storage.Add("v1.2/", "v1.2/notes.txt", "summary.txt");

        _fileSystem.GetDirectory("/v1.2").Delete(true);

        Assert.Equal(["summary.txt"], _storage.Objects.Keys);
    }

    [Theory]
    [InlineData("/", false, "/docs", "/summary.txt")]
    [InlineData("/", true, "/docs", "/docs/notes.txt", "/summary.txt")]
    [InlineData("/docs", false, "/docs/notes.txt")]
    [InlineData("/docs", true, "/docs/notes.txt")]
    public void GetLinks_ObjectsWithEmptySegments_AreSkipped(string fullName, bool recursive, params string[] expected)
    {
        _storage.Add("/", "/summary.txt", "docs/", "docs//", "docs//draft.txt", "docs/notes.txt", "summary.txt");

        Assert.Equal(expected, _fileSystem.GetDirectory(fullName).GetLinks("*", recursive).Select(x => x.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Exists_DirectoryWithoutMarkerObject_IsTrue()
    {
        _storage.Add("archive/2026/notes.txt");

        Assert.True(_fileSystem.GetDirectory("/archive").Exists);
        Assert.True(_fileSystem.GetDirectory("/archive/2026").Exists);
        Assert.False(_fileSystem.GetDirectory("/arch").Exists);
        Assert.IsType<DirectoryLink>(_fileSystem.GetExisting("/archive/2026"));
    }

    [Theory]
    [InlineData("/", false, "/archive", "/docs", "/summary.txt")]
    [InlineData("/", true, "/archive", "/archive/2026", "/archive/2026/notes.txt", "/archive/2026/report.txt", "/docs", "/docs/v1.2", "/docs/v1.2/draft.txt", "/summary.txt")]
    [InlineData("/archive", false, "/archive/2026")]
    [InlineData("/archive", true, "/archive/2026", "/archive/2026/notes.txt", "/archive/2026/report.txt")]
    public void GetLinks_DirectoryWithoutMarkerObject_IsListedOnce(string fullName, bool recursive, params string[] expected)
    {
        _storage.Add("archive/2026/notes.txt", "archive/2026/report.txt", "docs/", "docs/v1.2/draft.txt", "summary.txt");

        Assert.Equal(expected, _fileSystem.GetDirectory(fullName).GetLinks("*", recursive).Select(x => x.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Where(x => x.EndsWith(".txt")), _fileSystem.GetDirectory(fullName).GetFiles("*", recursive).Select(x => x.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Move_DestinationWithoutMarkerObject_ThrowsIOException()
    {
        _storage.Add("docs/", "docs/notes.txt", "archive/notes.txt");

        Assert.Throws<IOException>(() => _fileSystem.GetDirectory("/docs").Move(_fileSystem.GetDirectory("/archive")));
        Assert.Equal(["archive/notes.txt", "docs/", "docs/notes.txt"], _storage.Objects.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_DirectoryWithoutMarkerObjectToOtherFileSystem_MovesEveryFileAsync(bool async)
    {
        _storage.Add("docs/", "docs/2026/report.txt", "docs/notes.txt", "summary.txt");
        var source = _fileSystem.GetDirectory("/docs");
        var destination = MemoryFileSystem.CreateMemory().GetDirectory("/docs");

        if (async)
            await source.MoveAsync(destination);
        else
            source.Move(destination);

        Assert.Equal(["summary.txt"], _storage.Objects.Keys);
        Assert.Equal(["/docs/2026/report.txt", "/docs/notes.txt"], destination.GetFiles("*", true).Select(x => x.FullName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false, "docs//draft.txt")]
    [InlineData(true, "docs//draft.txt")]
    [InlineData(false, "docs/2026//draft.txt")]
    [InlineData(true, "docs/2026//draft.txt")]
    public async Task Move_ObjectWithEmptySegmentToOtherFileSystem_IsLeftInTheBucketAsync(bool async, string name)
    {
        _storage.Add("docs/", "docs/2026/", "docs/notes.txt", name);
        var destination = MemoryFileSystem.CreateMemory().GetDirectory("/docs");

        await MoveAsync(_fileSystem.GetDirectory("/docs"), destination, async);

        Assert.Equal([name], _storage.Objects.Keys);
        Assert.Equal(["/docs/2026", "/docs/notes.txt"], destination.GetLinks("*", true).Select(x => x.FullName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_MarkerObjectWithoutTrailingSeparatorToOtherFileSystem_IsDeletedAsync(bool async)
    {
        _storage.Add("docs", "docs/notes.txt");
        _storage.Objects["docs"].ContentType = "application/x-directory";
        var destination = MemoryFileSystem.CreateMemory().GetDirectory("/docs");

        await MoveAsync(_fileSystem.GetDirectory("/docs"), destination, async);

        Assert.Empty(_storage.Objects);
        Assert.Equal(["/docs/notes.txt"], destination.GetLinks("*", true).Select(x => x.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_DirectoryWithoutMarkerObjectMerged_MovesEveryFileAsync(bool async)
    {
        _storage.Add("archive/", "archive/report.txt", "docs/notes.txt");
        var source = _fileSystem.GetDirectory("/docs");
        var destination = _fileSystem.GetDirectory("/archive");

        if (async)
            await source.MoveAsync(destination, FileSystemConflictResolveMode.MergeDirectories);
        else
            source.Move(destination, FileSystemConflictResolveMode.MergeDirectories);

        Assert.Equal(["archive/", "archive/notes.txt", "archive/report.txt"], _storage.Objects.Keys);
    }

    [Fact]
    public void Copy_DirectoriesDifferingInLetterCase_CopiesFile()
    {
        _storage.Add("Docs/notes.txt", "docs/notes.txt");
        _fileSystem.GetFile("/Docs/notes.txt").WriteAllText("updated");

        _fileSystem.GetFile("/Docs/notes.txt").Copy(_fileSystem.GetFile("/docs/notes.txt"), true);

        Assert.Equal("updated", _fileSystem.GetFile("/docs/notes.txt").ReadAllText());
    }

    [Theory]
    [InlineData("docs/", "docs/v1.2/notes.txt")]
    [InlineData("docs/", "docs/notes.txt")]
    public void Delete_DirectoryWithContent_ThrowsIOException(params string[] names)
    {
        _storage.Add(names);

        Assert.Throws<IOException>(() => _fileSystem.GetDirectory("/docs").Delete());
        Assert.Equal(names, _storage.Objects.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_ManyObjectsWithEmptySegments_CountsOnlyTheOtherContentAsync(bool async)
    {
        var skipped = Enumerable.Range(0, 250).Select(x => $"docs//{x:D3}.txt").ToArray();
        _storage.Add([.. skipped, "docs/", "docs/notes.txt"]);
        var directory = _fileSystem.GetDirectory("/docs");

        await Assert.ThrowsAsync<IOException>(() => DeleteAsync(directory, async));
        Assert.Equal(skipped.Length + 2, _storage.Objects.Count);

        _fileSystem.GetFile("/docs/notes.txt").Delete();
        await DeleteAsync(directory, async);
        Assert.Equal(skipped, _storage.Objects.Keys);
    }

    [Theory]
    [InlineData(false, "docs")]
    [InlineData(true, "docs")]
    [InlineData(false, "docs", "docs//draft.txt")]
    [InlineData(true, "docs", "docs//draft.txt")]
    public async Task Delete_MarkerObjectWithoutTrailingSeparator_DeletesItAsync(bool async, params string[] names)
    {
        _storage.Add(names);
        _storage.Objects["docs"].ContentType = "application/x-directory";

        await DeleteAsync(_fileSystem.GetDirectory("/docs"), async);

        Assert.Equal(names.Skip(1), _storage.Objects.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_FileOfTheSameName_IsKeptAsync(bool async)
    {
        _storage.Add("docs/2026", "docs/2026/notes.txt");
        var directory = Assert.Single(_fileSystem.GetDirectory("/docs").GetDirectories());
        _storage.Objects.Remove("docs/2026/notes.txt");

        await DeleteAsync(directory, async);

        Assert.Equal(["docs/2026"], _storage.Objects.Keys);
    }

    [Fact]
    public async Task Delete_EmptyRoot_SucceedsAsync()
    {
        _fileSystem.GetDirectory("/").Delete();
        await _fileSystem.GetDirectory("/").DeleteAsync();

        Assert.Empty(_storage.Objects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetLinks_MarkerObjectWithoutTrailingSeparator_IsListedOnceAsync(bool async)
    {
        _storage.Add("docs/", "docs/2026", "docs/2026/notes.txt");
        _storage.Objects["docs/2026"].ContentType = "application/x-directory";
        var source = _fileSystem.GetDirectory("/docs");
        var destination = MemoryFileSystem.CreateMemory().GetDirectory("/docs");

        var links = async ? await source.GetLinksAsync() : source.GetLinks();
        var allLinks = async ? await source.GetLinksAsync("*", true) : source.GetLinks("*", true);
        if (async)
            await source.CopyAsync(destination);
        else
            source.Copy(destination);

        Assert.Equal(["/docs/2026"], links.Select(x => x.FullName));
        Assert.Equal(["/docs/2026", "/docs/2026/notes.txt"], allLinks.Select(x => x.FullName));
        Assert.Equal(["/docs/2026", "/docs/2026/notes.txt"], destination.GetLinks("*", true).Select(x => x.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GetLinks_MarkerObjectWithOtherContentType_IsDirectory()
    {
        _storage.Add("docs/", "docs/v1.2/", "docs/v1.2/notes.txt");
        _storage.Objects["docs/v1.2/"].ContentType = "application/octet-stream";

        Assert.IsType<DirectoryLink>(Assert.Single(_fileSystem.GetDirectory("/docs").GetLinks()));
        Assert.IsType<DirectoryLink>(_fileSystem.GetExisting("/docs/v1.2"));
    }

    [Fact]
    public void Create_DeletedRoot_AllowsToWriteAgain()
    {
        _storage.Add("docs/", "summary.txt");
        var root = _fileSystem.GetDirectory("/");
        var source = MemoryFileSystem.CreateMemory().GetDirectory("/docs");
        source.GetFile("notes.txt").WriteAllText("notes");

        root.Delete(true);
        source.Copy(root, true);

        Assert.Equal(["notes.txt"], _storage.Objects.Keys);
    }

    private static Task DeleteAsync(DirectoryLink directory, bool async) => async
        ? directory.DeleteAsync()
        : Task.Run(() => directory.Delete());
    private static Task MoveAsync(DirectoryLink source, DirectoryLink destination, bool async) => async
        ? source.MoveAsync(destination)
        : Task.Run(() => source.Move(destination));

    private sealed class FakeStorageClient : StorageClient
    {
        private const char DirectorySeparator = '/';

        private readonly Dictionary<string, byte[]> _contents = [];

        public SortedDictionary<string, Object> Objects { get; } = new(StringComparer.Ordinal);

        public void Add(params string[] names)
        {
            foreach (var name in names)
            {
                _contents[name] = new byte[7];
                Objects[name] = new Object { Name = name, ContentType = name.EndsWith(DirectorySeparator) ? "application/x-directory" : "text/plain", Size = 7 };
            }
        }

        public override Task<Object> GetObjectAsync(string bucket, string objectName, GetObjectOptions? options = null, CancellationToken cancellationToken = default)
        {
            return Objects.TryGetValue(objectName, out var result)
                ? Task.FromResult(result)
                : throw new GoogleApiException("storage", $"No such object: {objectName}") { HttpStatusCode = HttpStatusCode.NotFound };
        }
        public override async Task DeleteObjectAsync(string bucket, string objectName, DeleteObjectOptions? options = null, CancellationToken cancellationToken = default)
        {
            await GetObjectAsync(bucket, objectName, null, cancellationToken);
            Objects.Remove(objectName);
        }
        public override async Task<Object> UploadObjectAsync(string bucket, string objectName, string contentType, Stream source, UploadObjectOptions? options = null, CancellationToken cancellationToken = default, IProgress<IUploadProgress>? progress = null)
        {
            var content = new MemoryStream();
            await source.CopyToAsync(content, cancellationToken);
            _contents[objectName] = content.ToArray();

            return Objects[objectName] = new Object { Name = objectName, ContentType = contentType, Size = (ulong)content.Length };
        }
        public override async Task<Object> DownloadObjectAsync(string bucket, string objectName, Stream destination, DownloadObjectOptions? options = null, CancellationToken cancellationToken = default, IProgress<IDownloadProgress>? progress = null)
        {
            var result = await GetObjectAsync(bucket, objectName, null, cancellationToken);
            await destination.WriteAsync(_contents[objectName], cancellationToken);

            return result;
        }
        public override async Task<Object> CopyObjectAsync(string sourceBucket, string sourceObjectName, string? destinationBucket = null, string? destinationObjectName = null, CopyObjectOptions? options = null, CancellationToken cancellationToken = default)
        {
            var source = await GetObjectAsync(sourceBucket, sourceObjectName, null, cancellationToken);

            return Objects[destinationObjectName!] = new Object { Name = destinationObjectName, ContentType = source.ContentType, Size = source.Size };
        }
        public override PagedAsyncEnumerable<Objects, Object> ListObjectsAsync(string bucket, string? prefix = null, ListObjectsOptions? options = null) => new ObjectPages(Objects.Values, prefix ?? string.Empty, options);

        private sealed class ObjectPages(IEnumerable<Object> objects, string prefix, ListObjectsOptions? options) : PagedAsyncEnumerable<Objects, Object>
        {
            public override async IAsyncEnumerable<Objects> AsRawResponses()
            {
                for (var token = options?.PageToken; ;)
                {
                    var page = GetPage(token, 2);
                    yield return page;

                    token = page.NextPageToken;
                    if (token == null)
                        yield break;

                    await Task.Yield();
                }
            }
            public override Task<Page<Object>> ReadPageAsync(int pageSize, CancellationToken cancellationToken = default)
            {
                var page = GetPage(options?.PageToken, pageSize);
                return Task.FromResult(new Page<Object>(page.Items ?? [], page.NextPageToken));
            }
            private Objects GetPage(string? token, int pageSize)
            {
                var entries = objects
                    .Where(x => x.Name.StartsWith(prefix, StringComparison.Ordinal) && string.CompareOrdinal(x.Name, token) > 0)
                    .GroupBy(x => GetPrefix(x.Name) ?? x.Name)
                    .Where(x => string.CompareOrdinal(x.Key, token) > 0)
                    .ToList();
                var page = entries.Take(pageSize).ToList();

                var items = page.SelectMany(x => x).Where(x => GetPrefix(x.Name) is not { } name || name == x.Name && options?.IncludeTrailingDelimiter == true).ToList();
                var prefixes = page.Select(x => x.Key).Where(x => GetPrefix(x) != null).ToList();

                return new Objects
                {
                    Items = items.Count > 0 ? items : null,
                    Prefixes = prefixes.Count > 0 ? prefixes : null,
                    NextPageToken = entries.Count > pageSize ? page[^1].Key : null
                };
            }
            private string? GetPrefix(string name)
            {
                var index = options?.Delimiter == null ? -1 : name.IndexOf(DirectorySeparator, prefix.Length);
                return index < 0 ? null : name[..(index + 1)];
            }
        }
    }
}
