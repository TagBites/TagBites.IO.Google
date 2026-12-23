using System.Net;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using TagBites.IO.Operations;
using GoogleObject = Google.Apis.Storage.v1.Data.Object;

namespace TagBites.IO.Google;

internal class GoogleFileSystemOperations : IFileSystemAsyncWriteOperations, IFileSystemFeatureSupport, IDisposable
{
    private const string ContentType = "application/x-directory";
    private const char DirectorySeparator = '/';
    private const string DirectorySeparatorString = "/";
    private const string EmptySegment = DirectorySeparatorString + DirectorySeparatorString;

    private readonly string _bucketName;
    private readonly GoogleCredential? _credential;
    private readonly SemaphoreSlim _clientLock = new(1, 1);

    private StorageClient? _storageClient;

    public string Kind => "google";
    public string Name => _bucketName;

    FileSystemOperationsFeatures IFileSystemFeatureSupport.Features => FileSystemOperationsFeatures.ConcurrentWriteOperations | FileSystemOperationsFeatures.HierarchicalDirectories | FileSystemOperationsFeatures.RootedPaths;

    public GoogleFileSystemOperations(GoogleCredential credential, string bucketName)
    {
        _credential = credential ?? throw new ArgumentNullException(nameof(credential));
        _bucketName = bucketName ?? throw new ArgumentNullException(nameof(bucketName));
    }
    public GoogleFileSystemOperations(StorageClient client, string bucketName)
    {
        _storageClient = client ?? throw new ArgumentNullException(nameof(client));
        _bucketName = bucketName ?? throw new ArgumentNullException(nameof(bucketName));
    }


    public async Task<IFileSystemStructureLinkInfo?> GetLinkInfoAsync(string fullName)
    {
        var objectName = ToObjectName(fullName);
        if (objectName.Length == 0)
            return new DirectoryInfo(fullName);

        var client = await PrepareClientAsync();
        try
        {
            return GetInfo(await client.GetObjectAsync(_bucketName, objectName));
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return await GetDirectoryInfoAsync(client, fullName);
        }
    }
    private async Task<IFileSystemStructureLinkInfo?> GetDirectoryInfoAsync(StorageClient client, string fullName)
    {
        var directoryObjectName = ToDirectoryObjectName(fullName);
        try
        {
            var page = await client.ListObjectsAsync(_bucketName, directoryObjectName).ReadPageAsync(1);
            return page.FirstOrDefault() switch
            {
                null => null,
                { } marker when marker.Name == directoryObjectName => GetDirectoryInfo(marker),
                _ => new DirectoryInfo(fullName)
            };
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task ReadFileAsync(FileLink file, Stream stream)
    {
        var client = await PrepareClientAsync();
        await client.DownloadObjectAsync(_bucketName, ToObjectName(file.FullName), stream);
    }
    public async Task<IFileLinkInfo> WriteFileAsync(FileLink file, Stream stream, bool overwrite)
    {
        if (!overwrite && await ObjectExistsAsync(ToObjectName(file.FullName)))
            throw new IOException($"Unable to create a new file. File already exists: {file.FullName}");

        var client = await PrepareClientAsync();
        var result = await client.UploadObjectAsync(_bucketName, ToObjectName(file.FullName), "application/octet-stream", stream);

        return GetFileInfo(result);
    }
    public async Task<IFileLinkInfo> MoveFileAsync(FileLink source, FileLink destination, bool overwrite)
    {
        if (!overwrite && await ObjectExistsAsync(ToObjectName(destination.FullName)))
            throw new IOException($"Unable to move a new file. File already exists: {destination.FullName}");

        var client = await PrepareClientAsync();

        var result = await client.CopyObjectAsync(_bucketName, ToObjectName(source.FullName), _bucketName, ToObjectName(destination.FullName));
        await client.DeleteObjectAsync(_bucketName, ToObjectName(source.FullName));

        return GetFileInfo(result);
    }
    private async Task<bool> ObjectExistsAsync(string objectName) => await FindObjectAsync(objectName) != null;
    private async Task<GoogleObject?> FindObjectAsync(string objectName)
    {
        var client = await PrepareClientAsync();
        try
        {
            return await client.GetObjectAsync(_bucketName, objectName);
        }
        catch (GoogleApiException e) when (e.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
    public async Task DeleteFileAsync(FileLink file)
    {
        var client = await PrepareClientAsync();
        try
        {
            await client.DeleteObjectAsync(_bucketName, ToObjectName(file.FullName));
        }
        catch (GoogleApiException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<IFileSystemStructureLinkInfo> CreateDirectoryAsync(DirectoryLink directory)
    {
        var directoryFullName = ToDirectoryObjectName(directory.FullName);
        if (directoryFullName.Length == 0)
            return new DirectoryInfo(directory.FullName);

        var client = await PrepareClientAsync();
        var result = await client.UploadObjectAsync(_bucketName, directoryFullName, ContentType, new MemoryStream([]));

        return GetDirectoryInfo(result);
    }
    public async Task<IFileSystemStructureLinkInfo> MoveDirectoryAsync(DirectoryLink source, DirectoryLink destination)
    {
        var client = await PrepareClientAsync();
        var sourceFullName = ToDirectoryObjectName(source.FullName);
        var destinationFullName = ToDirectoryObjectName(destination.FullName);

        GoogleObject? marker = null;
        await foreach (var item in ListObjectsAsync(sourceFullName))
        {
            var destinationName = destinationFullName + item.Name[sourceFullName.Length..];
            var copy = await client.CopyObjectAsync(_bucketName, item.Name, _bucketName, destinationName);
            await client.DeleteObjectAsync(_bucketName, item.Name);

            if (item.Name == sourceFullName)
                marker = copy;
        }

        return marker != null
            ? GetDirectoryInfo(marker)
            : new DirectoryInfo(destination.FullName);
    }
    private async IAsyncEnumerable<GoogleObject> ListObjectsAsync(string prefix)
    {
        var client = await PrepareClientAsync();

        string? pageToken = null;
        do
        {
            var page = await client
                .ListObjectsAsync(_bucketName, prefix, new ListObjectsOptions { PageToken = pageToken })
                .ReadPageAsync(100);

            foreach (var item in page)
                yield return item;

            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));
    }
    public async Task DeleteDirectoryAsync(DirectoryLink directory, bool recursive)
    {
        var directoryFullName = ToDirectoryObjectName(directory.FullName);
        var client = await PrepareClientAsync();

        if (!recursive)
        {
            GoogleObject? marker = null;
            await foreach (var item in ListObjectsAsync(directoryFullName))
            {
                if (item.Name == directoryFullName)
                    marker = item;
                else if (IsAddressable(item.Name))
                    throw new IOException("Folder is not empty.");
            }

            if (marker == null && directoryFullName.Length > 0)
                marker = await FindObjectAsync(ToObjectName(directory.FullName));

            // An object without the trailing separator can also be a file of the same name
            if (marker != null && GetInfo(marker).IsDirectory == true)
                await client.DeleteObjectAsync(_bucketName, marker.Name);

            return;
        }

        await foreach (var item in ListObjectsAsync(directoryFullName))
            await client.DeleteObjectAsync(_bucketName, item.Name);
    }

    public async Task<IList<IFileSystemStructureLinkInfo>> GetLinksAsync(DirectoryLink directory, FileSystem.ListingOptions options)
    {
        var client = await PrepareClientAsync();

        var directoryFullName = ToDirectoryObjectName(directory.FullName);
        options.RecursiveHandled = true;

        var result = new List<IFileSystemStructureLinkInfo>();
        var directoryNames = new HashSet<string>();

        var pages = client.ListObjectsAsync(_bucketName, directoryFullName, new ListObjectsOptions
        {
            Delimiter = !options.Recursive ? DirectorySeparatorString : null,
            IncludeTrailingDelimiter = !options.Recursive && options.SearchForDirectories
        });

        await foreach (var page in pages.AsRawResponses())
        {
            foreach (var item in page.Items ?? [])
            {
                if (item.Name == directoryFullName || !IsAddressable(item.Name))
                    continue;

                AddParentDirectories(item.Name);

                var info = GetInfo(item);
                if (info.IsDirectory != true || directoryNames.Add(ToDirectoryObjectName(info.FullName)))
                    result.Add(info);
            }

            foreach (var prefix in page.Prefixes ?? [])
                if (IsAddressable(prefix))
                    AddDirectory(prefix);
        }

        return result;

        void AddParentDirectories(string objectName)
        {
            for (var index = directoryFullName.Length; (index = objectName.IndexOf(DirectorySeparator, index)) >= 0 && index < objectName.Length - 1; index++)
                AddDirectory(objectName[..(index + 1)]);
        }
        void AddDirectory(string objectName)
        {
            if (options.SearchForDirectories && directoryNames.Add(objectName))
                result.Add(new DirectoryInfo(ToFullName(objectName)));
        }
    }
    public async Task<IFileSystemStructureLinkInfo> UpdateMetadataAsync(FileSystemStructureLink link, IFileSystemLinkMetadata metadata)
    {
        var client = await PrepareClientAsync();
        var obj = await client.GetObjectAsync(_bucketName, ToObjectName(link.FullName));

        return GetInfo(obj);
    }

    private static IFileSystemStructureLinkInfo GetInfo(GoogleObject metadata) =>
        metadata.ContentType == ContentType || metadata.Name.EndsWith(DirectorySeparator)
            ? new DirectoryInfo(metadata)
            : new FileInfo(metadata);
    private static DirectoryInfo GetDirectoryInfo(GoogleObject metadata) => new(metadata);
    private static FileInfo GetFileInfo(GoogleObject metadata) => new(metadata);

    private static bool IsAddressable(string objectName) => objectName[0] != DirectorySeparator && !objectName.Contains(EmptySegment);
    private static string ToObjectName(string fullName) => fullName.TrimStart(DirectorySeparator);
    private static string ToFullName(string objectName) => DirectorySeparator + objectName.TrimEnd(DirectorySeparator);
    private static string ToDirectoryObjectName(string directoryFullName)
    {
        var objectName = ToObjectName(directoryFullName);

        return objectName.Length == 0
            ? objectName
            : objectName + DirectorySeparator;
    }

    private async Task<StorageClient> PrepareClientAsync()
    {
        if (_storageClient != null)
            return _storageClient;

        await _clientLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return _storageClient ??= await StorageClient.CreateAsync(_credential);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public void Dispose()
    {
        if (_credential != null)
            _storageClient?.Dispose();

        _clientLock.Dispose();
    }

    private class FileInfo(GoogleObject metadata) : IFileLinkInfo
    {
        private GoogleObject Metadata { get; } = metadata ?? throw new ArgumentNullException(nameof(metadata));

        public string FullName { get; } = ToFullName(metadata.Name);
        public bool Exists => true;
        public bool? IsDirectory => false;
        public DateTime? CreationTime => Metadata.TimeCreatedDateTimeOffset?.LocalDateTime;
        public DateTime? LastWriteTime => Metadata.UpdatedDateTimeOffset?.LocalDateTime;
        public bool IsHidden => false;
        public bool IsReadOnly => false;

        public string ContentPath => FullName;
        public FileHash Hash { get; } = GetHash(metadata.Md5Hash);
        public long Length => (long)(Metadata.Size ?? 0);

        // Cloud Storage returns the MD5 as base64
        private static FileHash GetHash(string? md5Base64)
        {
            if (string.IsNullOrEmpty(md5Base64))
                return FileHash.Empty;

            try
            {
                return new FileHash(FileHashAlgorithm.Md5, BitConverter.ToString(Convert.FromBase64String(md5Base64)));
            }
            catch (FormatException)
            {
                return FileHash.Empty;
            }
        }
    }
    private class DirectoryInfo : IFileSystemStructureLinkInfo
    {
        private GoogleObject? Metadata { get; }

        public string FullName { get; }
        public bool Exists => true;
        public bool? IsDirectory => true;
        public DateTime? CreationTime => Metadata?.TimeCreatedDateTimeOffset?.LocalDateTime;
        public DateTime? LastWriteTime => Metadata?.UpdatedDateTimeOffset?.LocalDateTime;
        public bool IsHidden => false;
        public bool IsReadOnly => false;

        public DirectoryInfo(GoogleObject metadata)
        {
            Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            FullName = ToFullName(metadata.Name);
        }
        public DirectoryInfo(string fullName) => FullName = fullName;
    }
}

