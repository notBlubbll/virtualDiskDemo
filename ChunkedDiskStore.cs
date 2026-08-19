using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using NWebDav.Server;
using NWebDav.Server.Helpers;
using NWebDav.Server.Http;
using NWebDav.Server.Locking;
using NWebDav.Server.Props;
using NWebDav.Server.Stores;
using FileAttributes = System.IO.FileAttributes;

public sealed class ContainerNode
{
    public string Name;
    public ContainerNode Parent;
    public bool IsDir;
    public List<ContainerNode> Children;
    public long Size;
    public List<long> Extents;
    public DateTime Creation;
    public DateTime LastWrite;
    public DateTime LastAccess;
    public FileAttributes Attributes;

    public string FullPath
    {
        get
        {
            if (Parent == null) return "/";
            string parent = Parent.FullPath;
            return parent == "/" ? "/" + Name : parent + "/" + Name;
        }
    }
}

public sealed class ChunkedContainer : IDisposable
{
    private const string Magic = "VDISK3.0";
    public const int ChunkSize = 65536;
    private const int HeaderSize = 64;

    public const long CapacityBytes = 2L * 1024 * 1024 * 1024;

    private readonly FileStream _stream;
    private readonly object _lock = new object();

    private long _totalChunks;
    private long _freeChunkHead;
    private long _metadataChunk;
    private long _metadataLength;

    public ContainerNode Root { get; private set; }

    private ChunkedContainer(FileStream stream, bool create)
    {
        _stream = stream;
        if (create) InitNew();
        else Load();
    }

    public static void Create(string path, string rootFolderName)
    {
        if (File.Exists(path)) return;
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (FileStream s = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (ChunkedContainer c = new ChunkedContainer(s, true))
        {
            ContainerNode vdisk = new ContainerNode
            {
                Name = rootFolderName,
                Parent = c.Root,
                IsDir = true,
                Children = new List<ContainerNode>(),
                Creation = DateTime.UtcNow,
                LastWrite = DateTime.UtcNow,
                LastAccess = DateTime.UtcNow,
                Attributes = FileAttributes.Directory
            };
            c.Root.Children.Add(vdisk);
            c.SaveMetadata();
        }
    }

    public static ChunkedContainer Open(string path)
    {
        FileStream s = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        return new ChunkedContainer(s, false);
    }

    public object SyncRoot => _lock;

    private void InitNew()
    {
        _totalChunks = 1;
        _freeChunkHead = -1;
        _metadataChunk = -1;
        _metadataLength = 0;
        DateTime now = DateTime.UtcNow;
        Root = new ContainerNode
        {
            Name = "",
            Parent = null,
            IsDir = true,
            Children = new List<ContainerNode>(),
            Creation = now,
            LastWrite = now,
            LastAccess = now,
            Attributes = FileAttributes.Directory
        };
        _stream.SetLength(ChunkSize);
        WriteHeader();
    }

    private void WriteHeader()
    {
        byte[] h = new byte[HeaderSize];
        byte[] magic = System.Text.Encoding.ASCII.GetBytes(Magic);
        Array.Copy(magic, 0, h, 0, 8);
        BitConverter.GetBytes(1).CopyTo(h, 8);
        BitConverter.GetBytes(ChunkSize).CopyTo(h, 12);
        BitConverter.GetBytes(_totalChunks).CopyTo(h, 16);
        BitConverter.GetBytes(_freeChunkHead).CopyTo(h, 24);
        BitConverter.GetBytes(_metadataChunk).CopyTo(h, 32);
        BitConverter.GetBytes(_metadataLength).CopyTo(h, 40);
        _stream.Position = 0;
        _stream.Write(h, 0, HeaderSize);
        _stream.Flush();
    }

    private void Load()
    {
        byte[] h = new byte[HeaderSize];
        _stream.Position = 0;
        int read = _stream.Read(h, 0, HeaderSize);
        if (read < HeaderSize) throw new InvalidDataException("Not a VDISK container (header too short).");
        string magic = System.Text.Encoding.ASCII.GetString(h, 0, 8);
        if (magic != Magic) throw new InvalidDataException("Not a VDISK container (bad magic).");
        long savedTotal = BitConverter.ToInt64(h, 16);
        _freeChunkHead = BitConverter.ToInt64(h, 24);
        _metadataChunk = BitConverter.ToInt64(h, 32);
        _metadataLength = BitConverter.ToInt64(h, 40);
        _totalChunks = _stream.Length / ChunkSize;
        for (long c = savedTotal; c < _totalChunks; c++) FreeChunk(c);
        if (_metadataChunk <= 0 || _metadataLength <= 0)
        {
            DateTime now = DateTime.UtcNow;
            Root = new ContainerNode { Name = "", Parent = null, IsDir = true, Children = new List<ContainerNode>(), Creation = now, LastWrite = now, LastAccess = now, Attributes = FileAttributes.Directory };
            return;
        }
        byte[] blob = new byte[_metadataLength];
        _stream.Position = _metadataChunk * ChunkSize;
        int got = 0;
        while (got < _metadataLength)
        {
            int r = _stream.Read(blob, got, (int)_metadataLength - got);
            if (r <= 0) break;
            got += r;
        }
        MetaDoc doc = JsonSerializer.Deserialize<MetaDoc>(blob);
        Root = BuildTree(doc.Entries);
    }

    private long AllocateChunk()
    {
        long c;
        if (_freeChunkHead != -1)
        {
            c = _freeChunkHead;
            _stream.Position = c * ChunkSize;
            byte[] nb = new byte[8];
            _stream.Read(nb, 0, 8);
            _freeChunkHead = BitConverter.ToInt64(nb, 0);
        }
        else
        {
            c = _totalChunks;
            _totalChunks++;
            _stream.SetLength(_totalChunks * ChunkSize);
        }
        return c;
    }

    private void FreeChunk(long c)
    {
        _stream.Position = c * ChunkSize;
        _stream.Write(BitConverter.GetBytes(_freeChunkHead), 0, 8);
        _freeChunkHead = c;
    }

    public int ReadData(ContainerNode node, long position, byte[] buffer, int offset, int count)
    {
        if (position >= node.Size) return 0;
        int toRead = (int)Math.Min(count, node.Size - position);
        int read = 0;
        while (toRead > 0)
        {
            long extentIdx = position / ChunkSize;
            long offInChunk = position % ChunkSize;
            long chunk = node.Extents[(int)extentIdx];
            int chunkRead = (int)Math.Min(toRead, ChunkSize - offInChunk);
            _stream.Position = chunk * ChunkSize + offInChunk;
            int r = _stream.Read(buffer, offset + read, chunkRead);
            if (r <= 0) break;
            read += r;
            position += r;
            toRead -= r;
        }
        return read;
    }

    public void WriteData(ContainerNode node, long position, byte[] buffer, int offset, int count)
    {
        EnsureExtents(node, position + count);
        int written = 0;
        while (count > 0)
        {
            long extentIdx = position / ChunkSize;
            long offInChunk = position % ChunkSize;
            long chunk = node.Extents[(int)extentIdx];
            int chunkWrite = (int)Math.Min(count, ChunkSize - offInChunk);
            _stream.Position = chunk * ChunkSize + offInChunk;
            _stream.Write(buffer, offset + written, chunkWrite);
            written += chunkWrite;
            position += chunkWrite;
            count -= chunkWrite;
        }
        if (position > node.Size) node.Size = position;
        node.LastWrite = DateTime.UtcNow;
        node.LastAccess = node.LastWrite;
    }

    private void EnsureExtents(ContainerNode node, long neededBytes)
    {
        long neededChunks = (neededBytes + ChunkSize - 1) / ChunkSize;
        while (node.Extents.Count < neededChunks) node.Extents.Add(AllocateChunk());
    }

    public void Truncate(ContainerNode node)
    {
        if (node.Extents != null)
        {
            foreach (long c in node.Extents) FreeChunk(c);
            node.Extents.Clear();
        }
        node.Size = 0;
    }

    public void RecursiveFree(ContainerNode node)
    {
        if (node.IsDir)
        {
            if (node.Children != null)
            {
                foreach (ContainerNode child in node.Children) RecursiveFree(child);
                node.Children.Clear();
            }
        }
        else
        {
            Truncate(node);
        }
    }

    public void SaveMetadata()
    {
        lock (_lock)
        {
            MetaDoc doc = new MetaDoc { ChunkSize = ChunkSize, Entries = Flatten(Root) };
            byte[] blob = JsonSerializer.SerializeToUtf8Bytes(doc);
            if (_metadataChunk > 0)
            {
                long oldChunks = (_metadataLength + ChunkSize - 1) / ChunkSize;
                for (long i = 0; i < oldChunks; i++) FreeChunk(_metadataChunk + i);
            }
            long needed = (blob.Length + ChunkSize - 1) / ChunkSize;
            long start = _totalChunks;
            _totalChunks += needed;
            _stream.SetLength(_totalChunks * ChunkSize);
            _stream.Position = start * ChunkSize;
            _stream.Write(blob, 0, blob.Length);
            _metadataChunk = start;
            _metadataLength = blob.Length;
            WriteHeader();
            _stream.Flush();
        }
    }

    private List<MetaEntry> Flatten(ContainerNode node)
    {
        List<MetaEntry> list = new List<MetaEntry>();
        void Visit(ContainerNode n)
        {
            list.Add(new MetaEntry
            {
                Path = n.FullPath,
                Dir = n.IsDir,
                Size = n.Size,
                Extents = n.Extents,
                Creation = n.Creation.Ticks,
                Write = n.LastWrite.Ticks,
                Access = n.LastAccess.Ticks,
                Attrs = (int)n.Attributes
            });
            if (n.IsDir && n.Children != null)
            {
                foreach (ContainerNode c in n.Children) Visit(c);
            }
        }
        Visit(node);
        return list;
    }

    private ContainerNode BuildTree(List<MetaEntry> entries)
    {
        DateTime now = DateTime.UtcNow;
        ContainerNode root = new ContainerNode { Name = "", Parent = null, IsDir = true, Children = new List<ContainerNode>(), Creation = now, LastWrite = now, LastAccess = now, Attributes = FileAttributes.Directory };
        if (entries == null) return root;
        List<MetaEntry> sorted = new List<MetaEntry>(entries);
        sorted.Sort((a, b) => a.Path.Split('/').Length.CompareTo(b.Path.Split('/').Length));
        foreach (MetaEntry e in sorted)
        {
            if (e.Path == "/" || string.IsNullOrEmpty(e.Path)) continue;
            string[] parts = e.Path.Trim('/').Split('/');
            ContainerNode cur = root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                ContainerNode next = cur.Children.Find(c => c.Name.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
                if (next == null)
                {
                    next = new ContainerNode { Name = parts[i], Parent = cur, IsDir = true, Children = new List<ContainerNode>(), Creation = now, LastWrite = now, LastAccess = now, Attributes = FileAttributes.Directory };
                    cur.Children.Add(next);
                }
                cur = next;
            }
            string leaf = parts[parts.Length - 1];
            ContainerNode existing = cur.Children.Find(c => c.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new ContainerNode { Name = leaf, Parent = cur, IsDir = e.Dir, Children = e.Dir ? new List<ContainerNode>() : null, Extents = e.Dir ? null : new List<long>(), Creation = DateTime.FromBinary(e.Creation), LastWrite = DateTime.FromBinary(e.Write), LastAccess = DateTime.FromBinary(e.Access), Attributes = (FileAttributes)e.Attrs, Size = e.Size };
                if (!e.Dir && e.Extents != null) existing.Extents = new List<long>(e.Extents);
                cur.Children.Add(existing);
            }
        }
        return root;
    }

    public ContainerNode Find(string path)
    {
        if (path == "/" || string.IsNullOrEmpty(path)) return Root;
        string[] parts = path.Trim('/').Split('/');
        ContainerNode cur = Root;
        foreach (string p in parts)
        {
            if (!cur.IsDir) return null;
            cur = cur.Children.Find(c => c.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (cur == null) return null;
        }
        return cur;
    }

    public long GetUsedBytes()
    {
        long sum = 0;
        void Walk(ContainerNode n)
        {
            if (n.IsDir) { if (n.Children != null) foreach (ContainerNode c in n.Children) Walk(c); }
            else sum += n.Size;
        }
        Walk(Root);
        return sum;
    }

    public long GetAvailableBytes() => Math.Max(0, CapacityBytes - GetUsedBytes());

    public void Dispose()
    {
        try { _stream.Flush(); _stream.Dispose(); } catch { }
    }

    private class MetaDoc
    {
        public int ChunkSize { get; set; }
        public List<MetaEntry> Entries { get; set; }
    }

    private class MetaEntry
    {
        public string Path { get; set; }
        public bool Dir { get; set; }
        public long Size { get; set; }
        public List<long> Extents { get; set; }
        public long Creation { get; set; }
        public long Write { get; set; }
        public long Access { get; set; }
        public int Attrs { get; set; }
    }
}

public sealed class ChunkedDiskStore : IStore
{
    private readonly ChunkedContainer _container;
    private readonly ILockingManager _lockingManager;

    public ChunkedDiskStore(ChunkedContainer container, ILockingManager lockingManager)
    {
        _container = container;
        _lockingManager = lockingManager;
    }

    private static string GetPathFromUri(Uri uri)
    {
        string p = Uri.UnescapeDataString(uri.AbsolutePath);
        if (string.IsNullOrEmpty(p) || p == "/") return "/";
        return p.TrimEnd('/');
    }

    public Task<IStoreItem> GetItemAsync(Uri uri, IHttpContext httpContext)
    {
        ContainerNode node = _container.Find(GetPathFromUri(uri));
        if (node == null) return Task.FromResult<IStoreItem>(null);
        if (node.IsDir) return Task.FromResult<IStoreItem>(new ChunkedCollection(_container, _lockingManager, node));
        return Task.FromResult<IStoreItem>(new ChunkedItem(_container, _lockingManager, node));
    }

    public Task<IStoreCollection> GetCollectionAsync(Uri uri, IHttpContext httpContext)
    {
        ContainerNode node = _container.Find(GetPathFromUri(uri));
        if (node == null || !node.IsDir) return Task.FromResult<IStoreCollection>(null);
        return Task.FromResult<IStoreCollection>(new ChunkedCollection(_container, _lockingManager, node));
    }
}

public sealed class ChunkedCollection : IStoreCollection
{
    private static readonly XElement s_collection = new XElement(WebDavNamespaces.DavNs + "collection");

    private readonly ChunkedContainer _container;
    private readonly ILockingManager _lockingManager;
    private readonly ContainerNode _node;

    public ChunkedCollection(ChunkedContainer container, ILockingManager lockingManager, ContainerNode node)
    {
        _container = container;
        _lockingManager = lockingManager;
        _node = node;
    }

    public bool IsWritable => true;
    public string Name => _node.Name;
    public string UniqueKey => _node.FullPath;
    public ILockingManager LockingManager => _lockingManager;
    public InfiniteDepthMode InfiniteDepthMode => InfiniteDepthMode.Rejected;
    public IPropertyManager PropertyManager => DefaultPropertyManager;

    public static PropertyManager<ChunkedCollection> DefaultPropertyManager { get; } = new PropertyManager<ChunkedCollection>(new DavProperty<ChunkedCollection>[]
    {
        new DavCreationDate<ChunkedCollection> { Getter = (c, x) => x._node.Creation },
        new DavDisplayName<ChunkedCollection> { Getter = (c, x) => x._node.Name },
        new DavGetLastModified<ChunkedCollection> { Getter = (c, x) => x._node.LastWrite },
        new DavGetResourceType<ChunkedCollection> { Getter = (c, x) => new[] { s_collection } },
        new DavLockDiscoveryDefault<ChunkedCollection>(),
        new DavSupportedLockDefault<ChunkedCollection>(),
        new DavExtCollectionChildCount<ChunkedCollection> { Getter = (c, x) => x._node.Children == null ? 0 : x._node.Children.Count },
        new DavExtCollectionIsFolder<ChunkedCollection> { Getter = (c, x) => true },
        new DavExtCollectionIsHidden<ChunkedCollection> { Getter = (c, x) => (x._node.Attributes & FileAttributes.Hidden) != 0 },
        new DavExtCollectionIsStructuredDocument<ChunkedCollection> { Getter = (c, x) => false },
        new DavExtCollectionHasSubs<ChunkedCollection> { Getter = (c, x) => x._node.Children != null && x._node.Children.Exists(ch => ch.IsDir) },
        new DavExtCollectionNoSubs<ChunkedCollection> { Getter = (c, x) => false },
        new DavExtCollectionObjectCount<ChunkedCollection> { Getter = (c, x) => x._node.Children == null ? 0 : x._node.Children.FindAll(ch => !ch.IsDir).Count },
        new DavExtCollectionReserved<ChunkedCollection> { Getter = (c, x) => !x.IsWritable },
        new DavExtCollectionVisibleCount<ChunkedCollection> { Getter = (c, x) => x._node.Children == null ? 0 : x._node.Children.Count },
        new DavQuotaAvailableBytes<ChunkedCollection> { Getter = (c, x) => x._container.GetAvailableBytes() },
        new DavQuotaUsedBytes<ChunkedCollection> { Getter = (c, x) => x._container.GetUsedBytes() },
        new Win32CreationTime<ChunkedCollection> { Getter = (c, x) => x._node.Creation, Setter = (c, x, v) => { x._node.Creation = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32LastAccessTime<ChunkedCollection> { Getter = (c, x) => x._node.LastAccess, Setter = (c, x, v) => { x._node.LastAccess = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32LastModifiedTime<ChunkedCollection> { Getter = (c, x) => x._node.LastWrite, Setter = (c, x, v) => { x._node.LastWrite = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32FileAttributes<ChunkedCollection> { Getter = (c, x) => x._node.Attributes, Setter = (c, x, v) => { x._node.Attributes = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } }
    });

    public Task<Stream> GetReadableStreamAsync(IHttpContext httpContext) => Task.FromResult<Stream>(null);
    public Task<DavStatusCode> UploadFromStreamAsync(IHttpContext httpContext, Stream inputStream) => Task.FromResult(DavStatusCode.Conflict);

    public Task<IStoreItem> GetItemAsync(string name, IHttpContext httpContext)
    {
        ContainerNode child = _node.Children == null ? null : _node.Children.Find(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (child == null) return Task.FromResult<IStoreItem>(null);
        if (child.IsDir) return Task.FromResult<IStoreItem>(new ChunkedCollection(_container, _lockingManager, child));
        return Task.FromResult<IStoreItem>(new ChunkedItem(_container, _lockingManager, child));
    }

    public Task<IEnumerable<IStoreItem>> GetItemsAsync(IHttpContext httpContext)
    {
        List<IStoreItem> items = new List<IStoreItem>();
        if (_node.Children != null)
        {
            foreach (ContainerNode child in _node.Children)
            {
                if (child.IsDir) items.Add(new ChunkedCollection(_container, _lockingManager, child));
                else items.Add(new ChunkedItem(_container, _lockingManager, child));
            }
        }
        return Task.FromResult<IEnumerable<IStoreItem>>(items);
    }

    public Task<StoreCollectionResult> CreateCollectionAsync(string name, bool overwrite, IHttpContext httpContext)
    {
        lock (_container.SyncRoot)
        {
            ContainerNode existing = _node.Children.Find(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing != null && !overwrite) return Task.FromResult(new StoreCollectionResult(DavStatusCode.PreconditionFailed));
            if (existing != null) return Task.FromResult(new StoreCollectionResult(DavStatusCode.NoContent, new ChunkedCollection(_container, _lockingManager, existing)));
            DateTime now = DateTime.UtcNow;
            ContainerNode child = new ContainerNode { Name = name, Parent = _node, IsDir = true, Children = new List<ContainerNode>(), Creation = now, LastWrite = now, LastAccess = now, Attributes = FileAttributes.Directory };
            _node.Children.Add(child);
            _node.LastWrite = now;
            _container.SaveMetadata();
            return Task.FromResult(new StoreCollectionResult(DavStatusCode.Created, new ChunkedCollection(_container, _lockingManager, child)));
        }
    }

    public Task<StoreItemResult> CreateItemAsync(string name, bool overwrite, IHttpContext httpContext)
    {
        lock (_container.SyncRoot)
        {
            ContainerNode existing = _node.Children.Find(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing != null && !existing.IsDir && !overwrite) return Task.FromResult(new StoreItemResult(DavStatusCode.PreconditionFailed));
            if (existing != null && !existing.IsDir) return Task.FromResult(new StoreItemResult(DavStatusCode.NoContent, new ChunkedItem(_container, _lockingManager, existing)));
            DateTime now = DateTime.UtcNow;
            ContainerNode child = new ContainerNode { Name = name, Parent = _node, IsDir = false, Children = null, Extents = new List<long>(), Creation = now, LastWrite = now, LastAccess = now, Attributes = FileAttributes.Normal, Size = 0 };
            _node.Children.Add(child);
            _node.LastWrite = now;
            _container.SaveMetadata();
            return Task.FromResult(new StoreItemResult(DavStatusCode.Created, new ChunkedItem(_container, _lockingManager, child)));
        }
    }

    public Task<DavStatusCode> DeleteItemAsync(string name, IHttpContext httpContext)
    {
        lock (_container.SyncRoot)
        {
            ContainerNode child = _node.Children.Find(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (child == null) return Task.FromResult(DavStatusCode.NotFound);
            _container.RecursiveFree(child);
            _node.Children.Remove(child);
            _node.LastWrite = DateTime.UtcNow;
            _container.SaveMetadata();
            return Task.FromResult(DavStatusCode.Ok);
        }
    }

    public bool SupportsFastMove(IStoreCollection destination, string destinationName, bool overwrite, IHttpContext httpContext) => destination is ChunkedCollection;

    public Task<StoreItemResult> MoveItemAsync(string sourceName, IStoreCollection destination, string destinationName, bool overwrite, IHttpContext httpContext)
    {
        ChunkedCollection destCol = destination as ChunkedCollection;
        if (destCol == null) return Task.FromResult(new StoreItemResult(DavStatusCode.Forbidden));
        lock (_container.SyncRoot)
        {
            ContainerNode src = _node.Children.Find(c => c.Name.Equals(sourceName, StringComparison.OrdinalIgnoreCase));
            if (src == null) return Task.FromResult(new StoreItemResult(DavStatusCode.NotFound));
            ContainerNode existing = destCol._node.Children.Find(c => c.Name.Equals(destinationName, StringComparison.OrdinalIgnoreCase));
            if (existing != null && !overwrite) return Task.FromResult(new StoreItemResult(DavStatusCode.PreconditionFailed));
            if (existing != null) { _container.RecursiveFree(existing); destCol._node.Children.Remove(existing); }
            _node.Children.Remove(src);
            src.Parent = destCol._node;
            src.Name = destinationName;
            destCol._node.Children.Add(src);
            destCol._node.LastWrite = DateTime.UtcNow;
            _node.LastWrite = DateTime.UtcNow;
            _container.SaveMetadata();
            if (src.IsDir) return Task.FromResult(new StoreItemResult(DavStatusCode.Created, new ChunkedCollection(_container, _lockingManager, src)));
            return Task.FromResult(new StoreItemResult(DavStatusCode.Created, new ChunkedItem(_container, _lockingManager, src)));
        }
    }

    public async Task<StoreItemResult> CopyAsync(IStoreCollection destination, string name, bool overwrite, IHttpContext httpContext)
    {
        StoreCollectionResult result = await destination.CreateCollectionAsync(name, overwrite, httpContext).ConfigureAwait(false);
        return new StoreItemResult(result.Result, result.Collection);
    }
}

public sealed class ChunkedItem : IStoreItem
{
    private readonly ChunkedContainer _container;
    private readonly ILockingManager _lockingManager;
    private readonly ContainerNode _node;

    public ChunkedItem(ChunkedContainer container, ILockingManager lockingManager, ContainerNode node)
    {
        _container = container;
        _lockingManager = lockingManager;
        _node = node;
    }

    public bool IsWritable => true;
    public string Name => _node.Name;
    public string UniqueKey => _node.FullPath;
    public ILockingManager LockingManager => _lockingManager;
    public IPropertyManager PropertyManager => DefaultPropertyManager;

    public static PropertyManager<ChunkedItem> DefaultPropertyManager { get; } = new PropertyManager<ChunkedItem>(new DavProperty<ChunkedItem>[]
    {
        new DavCreationDate<ChunkedItem> { Getter = (c, x) => x._node.Creation },
        new DavDisplayName<ChunkedItem> { Getter = (c, x) => x._node.Name },
        new DavGetContentLength<ChunkedItem> { Getter = (c, x) => x._node.Size },
        new DavGetContentType<ChunkedItem> { Getter = (c, x) => MimeTypeHelper.GetMimeType(x._node.Name) },
        new DavGetLastModified<ChunkedItem> { Getter = (c, x) => x._node.LastWrite },
        new DavGetResourceType<ChunkedItem> { Getter = (c, x) => null },
        new DavLockDiscoveryDefault<ChunkedItem>(),
        new DavSupportedLockDefault<ChunkedItem>(),
        new DavExtCollectionIsHidden<ChunkedItem> { Getter = (c, x) => (x._node.Attributes & FileAttributes.Hidden) != 0 },
        new Win32CreationTime<ChunkedItem> { Getter = (c, x) => x._node.Creation, Setter = (c, x, v) => { x._node.Creation = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32LastAccessTime<ChunkedItem> { Getter = (c, x) => x._node.LastAccess, Setter = (c, x, v) => { x._node.LastAccess = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32LastModifiedTime<ChunkedItem> { Getter = (c, x) => x._node.LastWrite, Setter = (c, x, v) => { x._node.LastWrite = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } },
        new Win32FileAttributes<ChunkedItem> { Getter = (c, x) => x._node.Attributes, Setter = (c, x, v) => { x._node.Attributes = v; x._container.SaveMetadata(); return DavStatusCode.Ok; } }
    });

    public Task<Stream> GetReadableStreamAsync(IHttpContext httpContext)
    {
        return Task.FromResult<Stream>(new ChunkedReadStream(_container, _node));
    }

    public async Task<DavStatusCode> UploadFromStreamAsync(IHttpContext httpContext, Stream inputStream)
    {
        try
        {
            lock (_container.SyncRoot) { _container.Truncate(_node); }
            byte[] buf = new byte[65536];
            int n;
            long pos = 0;
            while ((n = await inputStream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                lock (_container.SyncRoot) { _container.WriteData(_node, pos, buf, 0, n); }
                pos += n;
            }
            _container.SaveMetadata();
            return DavStatusCode.Ok;
        }
        catch
        {
            return DavStatusCode.InternalServerError;
        }
    }

    public async Task<StoreItemResult> CopyAsync(IStoreCollection destination, string name, bool overwrite, IHttpContext httpContext)
    {
        ChunkedCollection destCol = destination as ChunkedCollection;
        if (destCol == null) return new StoreItemResult(DavStatusCode.Forbidden);
        StoreItemResult result = await destCol.CreateItemAsync(name, overwrite, httpContext).ConfigureAwait(false);
        if (result.Item != null)
        {
            using (Stream src = await GetReadableStreamAsync(httpContext).ConfigureAwait(false))
            {
                DavStatusCode r = await result.Item.UploadFromStreamAsync(httpContext, src).ConfigureAwait(false);
                if (r != DavStatusCode.Ok) return new StoreItemResult(r, result.Item);
            }
        }
        return new StoreItemResult(result.Result, result.Item);
    }
}

internal sealed class ChunkedReadStream : Stream
{
    private readonly ChunkedContainer _container;
    private readonly ContainerNode _node;
    private long _position;

    public ChunkedReadStream(ChunkedContainer container, ContainerNode node)
    {
        _container = container;
        _node = node;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _node.Size;
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_container.SyncRoot)
        {
            int r = _container.ReadData(_node, _position, buffer, offset, count);
            _position += r;
            return r;
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}