// AssetStoreAccount — the authenticated half of manage_asset_store. Reuses the
// editor's own signed-in Asset Store session through the Package Manager
// window's internal services (UnityEditor.PackageManager.UI.Internal, Unity 6):
//
//   ServicesContainer.instance.Resolve<T>()     service locator (ScriptableSingleton)
//   IUnityConnectProxy.isUserLoggedIn / isUserInfoReady
//   IAssetStoreRestAPI.GetPurchases(PurchasesQueryArgs, Action<AssetStorePurchases>, Action<UIError>)
//   IAssetStoreRestAPI.GetProductDetail(long, Action<AssetStoreProductInfo>, Action<UIError>)
//   IAssetStoreDownloadManager.Download(IEnumerable<long>) / GetDownloadOperation(long?) /
//     AbortDownload(long?) / onDownloadError
//
// The OAuth token stays inside those services: nothing here reads, logs or
// returns it. Every member is probed once; anything missing makes the
// account actions answer NOT_SUPPORTED (with the missing members) while the
// local cache actions keep working. Shapes differ between 6000.0 and 6000.6
// (List<T> vs T[] fields, PageFilters vs IPageFilters in the query ctor),
// so collections are read as IEnumerable and the query is built from
// whichever 4-argument constructor exists.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace UnityMCP
{
    internal sealed class OwnedAssetInfo
    {
        public long ProductId;
        public string DisplayName;
        public string PurchasedTime;
        public List<string> Tags = new List<string>();
        public bool IsHidden;
    }

    internal sealed class OwnedAssetPage
    {
        public long Total;
        public List<OwnedAssetInfo> Items = new List<OwnedAssetInfo>();
        public List<KeyValuePair<string, long>> Categories = new List<KeyValuePair<string, long>>();
    }

    internal sealed class AssetStoreSizeInfo
    {
        public string SupportedUnityVersion;
        public ulong DownloadSize;
        public ulong AssetCount;
    }

    internal sealed class AssetStoreProductDetails
    {
        public long ProductId;
        public long VersionId;
        public string DisplayName;
        public string PackageName;
        public string PublisherName;
        public string Category;
        public string Version;
        public string PublishedDate;
        public string FirstPublishedDate;
        public string State;
        public string Description;
        public string PublishNotes;
        public string ProductUrl;
        public string PublisherUrl;
        public List<string> SupportedVersions = new List<string>();
        public List<AssetStoreSizeInfo> Sizes = new List<AssetStoreSizeInfo>();
    }

    internal sealed class AssetStoreDownloadSnapshot
    {
        public long ProductId;
        /// <summary>Unity's DownloadState name (Connecting, Downloading, Paused, Completed, Decrypting, Aborted, Error, …).</summary>
        public string State;
        public float Progress;
        public ulong DownloadedBytes;
        public ulong TotalBytes;
        public string ErrorMessage;
        public string PackagePath;
        public bool InProgress;
        public bool Paused;
    }

    /// <summary>Seam over the editor's Asset Store services (a fake in tests).</summary>
    internal interface IAssetStoreAccount
    {
        /// <summary>null when every member bound; otherwise why the account features are unavailable.</summary>
        string UnavailableReason { get; }
        IReadOnlyList<string> MissingMembers { get; }
        bool CanDownload { get; }
        bool IsLoggedIn { get; }
        bool IsUserInfoReady { get; }
        void GetOwnedAssets(string search, int startIndex, int limit, long[] productIds, Action<OwnedAssetPage> ok, Action<string> fail);
        void GetProductDetails(long productId, Action<AssetStoreProductDetails> ok, Action<string> fail);
        bool StartDownload(long productId, out string error);
        AssetStoreDownloadSnapshot GetDownload(long productId);
        List<AssetStoreDownloadSnapshot> ListDownloads();
        bool AbortDownload(long productId, out string error);
        /// <summary>The last download error the editor reported for this product (null when none).</summary>
        string LastDownloadError(long productId);
    }

    internal sealed class ReflectedAssetStoreAccount : IAssetStoreAccount
    {
        private const string Ns = "UnityEditor.PackageManager.UI.Internal.";
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static ReflectedAssetStoreAccount s_Instance;
        public static ReflectedAssetStoreAccount Instance => s_Instance ?? (s_Instance = new ReflectedAssetStoreAccount());

        private readonly List<string> _missing = new List<string>();
        private string _unavailable;
        private bool _bound;

        private Assembly _asm;
        private PropertyInfo _containerInstance;
        private MethodInfo _resolve;
        private Type _connectIface, _restIface, _downloadIface;
        private PropertyInfo _isLoggedIn, _isUserInfoReady;
        private MethodInfo _getPurchases, _getProductDetail;
        private ConstructorInfo _queryCtor;
        private Type _pageFiltersType;
        private FieldInfo _queryProductIds;
        private MethodInfo _download, _getDownloadOperation, _abortDownload;
        private FieldInfo _downloadOperations;
        private bool _errorHooked;
        private readonly Dictionary<long, string> _lastErrors = new Dictionary<long, string>();

        public IReadOnlyList<string> MissingMembers { get { Bind(); return _missing; } }
        public string UnavailableReason { get { Bind(); return _unavailable; } }
        public bool CanDownload { get { Bind(); return _unavailable == null && _download != null && _getDownloadOperation != null; } }

        private void Bind()
        {
            if (_bound) return;
            _bound = true;
            try { BindCore(); }
            catch (Exception ex) { _unavailable = "Asset Store services could not be bound: " + (ex.InnerException ?? ex).Message; }
            if (_unavailable == null && _missing.Count > 0)
                _unavailable = "This editor's Package Manager internals differ from the supported Unity 6 shape (missing: " + string.Join(", ", _missing) + ").";
        }

        private void BindCore()
        {
            _asm = typeof(UnityEditor.EditorWindow).Assembly;
            var container = FindType("ServicesContainer");
            if (container == null) { _missing.Add("ServicesContainer"); return; }
            _asm = container.Assembly;
            _containerInstance = container.BaseType?.GetProperty("instance", AnyStatic | BindingFlags.FlattenHierarchy);
            if (_containerInstance == null) _missing.Add("ServicesContainer.instance");
            _resolve = container.GetMethods(AnyInstance).FirstOrDefault(m => m.Name == "Resolve" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (_resolve == null) _missing.Add("ServicesContainer.Resolve<T>()");

            _connectIface = Need("IUnityConnectProxy");
            _restIface = Need("IAssetStoreRestAPI");
            _downloadIface = FindType("IAssetStoreDownloadManager");
            if (_connectIface != null)
            {
                _isLoggedIn = _connectIface.GetProperty("isUserLoggedIn");
                _isUserInfoReady = _connectIface.GetProperty("isUserInfoReady");
                if (_isLoggedIn == null) _missing.Add("IUnityConnectProxy.isUserLoggedIn");
            }
            if (_restIface != null)
            {
                _getPurchases = _restIface.GetMethod("GetPurchases");
                _getProductDetail = _restIface.GetMethod("GetProductDetail");
                if (_getPurchases == null || _getPurchases.GetParameters().Length != 3) { _missing.Add("IAssetStoreRestAPI.GetPurchases(query, ok, error)"); _getPurchases = null; }
                if (_getProductDetail == null || _getProductDetail.GetParameters().Length != 3) { _missing.Add("IAssetStoreRestAPI.GetProductDetail(id, ok, error)"); _getProductDetail = null; }
            }
            var queryType = Need("PurchasesQueryArgs");
            _pageFiltersType = FindType("PageFilters");
            if (queryType != null)
            {
                _queryCtor = queryType.GetConstructors(AnyInstance).FirstOrDefault(c =>
                {
                    var p = c.GetParameters();
                    return p.Length == 4 && p[0].ParameterType == typeof(int) && p[1].ParameterType == typeof(int) && p[2].ParameterType == typeof(string);
                });
                if (_queryCtor == null) _missing.Add("PurchasesQueryArgs(int, int, string, filters)");
                _queryProductIds = queryType.GetField("productIds", AnyInstance);
            }
            if (_downloadIface != null)
            {
                _download = _downloadIface.GetMethod("Download", new[] { typeof(IEnumerable<long>) });
                _getDownloadOperation = _downloadIface.GetMethod("GetDownloadOperation", new[] { typeof(long?) });
                _abortDownload = _downloadIface.GetMethod("AbortDownload", new[] { typeof(long?) });
                var impl = FindType("AssetStoreDownloadManager");
                _downloadOperations = impl?.GetField("m_DownloadOperations", AnyInstance);
            }
        }

        private Type FindType(string name)
        {
            // UnityEditor.CoreModule in Unity 6; the PackageManager module is the other plausible home.
            return _asm.GetType(Ns + name) ?? typeof(UnityEditor.PackageManager.Client).Assembly.GetType(Ns + name);
        }

        private Type Need(string name)
        {
            var t = FindType(name);
            if (t == null) _missing.Add(name);
            return t;
        }

        private object Service(Type iface)
        {
            if (iface == null || _containerInstance == null || _resolve == null) return null;
            var container = _containerInstance.GetValue(null);
            return container == null ? null : _resolve.MakeGenericMethod(iface).Invoke(container, null);
        }

        public bool IsLoggedIn
        {
            get
            {
                if (UnavailableReason != null || _isLoggedIn == null) return false;
                try { return Service(_connectIface) is object c && (bool)_isLoggedIn.GetValue(c); }
                catch { return false; }
            }
        }

        public bool IsUserInfoReady
        {
            get
            {
                if (UnavailableReason != null || _isUserInfoReady == null) return false;
                try { return Service(_connectIface) is object c && (bool)_isUserInfoReady.GetValue(c); }
                catch { return false; }
            }
        }

        // ─── purchases / product details ──────────────────────────────

        public void GetOwnedAssets(string search, int startIndex, int limit, long[] productIds, Action<OwnedAssetPage> ok, Action<string> fail)
        {
            if (UnavailableReason != null || _getPurchases == null || _queryCtor == null) { fail(UnavailableReason ?? "GetPurchases is unavailable"); return; }
            object query;
            try { query = BuildQuery(search, startIndex, limit, productIds); }
            catch (Exception ex) { fail("Could not build the purchases query: " + (ex.InnerException ?? ex).Message); return; }
            var rest = Service(_restIface);
            if (rest == null) { fail("IAssetStoreRestAPI service is not registered"); return; }
            var ps = _getPurchases.GetParameters();
            var relay = new CallbackRelay(v => ok(ToPage(v)), e => fail(DescribeUIError(e)));
            _getPurchases.Invoke(rest, new[] { query, relay.As(ps[1].ParameterType), relay.AsError(ps[2].ParameterType) });
        }

        private object BuildQuery(string search, int startIndex, int limit, long[] productIds)
        {
            var filtersType = _queryCtor.GetParameters()[3].ParameterType;
            object filters = null;
            // 6000.6 copies from an IPageFilters (null-unsafe), 6000.0 reads a PageFilters: give both a default one.
            if (_pageFiltersType != null && filtersType.IsAssignableFrom(_pageFiltersType) && _pageFiltersType.GetConstructor(Type.EmptyTypes) != null)
                filters = Activator.CreateInstance(_pageFiltersType);
            var query = _queryCtor.Invoke(new object[] { startIndex, limit, search ?? "", filters });
            if (productIds != null && productIds.Length > 0 && _queryProductIds != null)
            {
                var ft = _queryProductIds.FieldType;
                if (ft == typeof(long[])) _queryProductIds.SetValue(query, productIds);
                else if (ft.IsAssignableFrom(typeof(List<long>))) _queryProductIds.SetValue(query, productIds.ToList());
            }
            return query;
        }

        private static OwnedAssetPage ToPage(object purchases)
        {
            var page = new OwnedAssetPage();
            if (purchases == null) return page;
            page.Total = ToLong(Field(purchases, "total"));
            if (Field(purchases, "list") is IEnumerable list)
                foreach (var item in list)
                {
                    if (item == null) continue;
                    var info = new OwnedAssetInfo
                    {
                        ProductId = ToLong(Field(item, "productId")),
                        DisplayName = Field(item, "displayName") as string,
                        PurchasedTime = Field(item, "purchasedTime") as string,
                        IsHidden = Field(item, "isHidden") is bool h && h
                    };
                    if (Field(item, "tags") is IEnumerable tags)
                        foreach (var tag in tags) if (tag != null) info.Tags.Add(tag.ToString());
                    page.Items.Add(info);
                }
            if (Field(purchases, "categories") is IEnumerable cats)
                foreach (var c in cats)
                    if (c != null) page.Categories.Add(new KeyValuePair<string, long>(Field(c, "name") as string ?? "", ToLong(Field(c, "count"))));
            return page;
        }

        public void GetProductDetails(long productId, Action<AssetStoreProductDetails> ok, Action<string> fail)
        {
            if (UnavailableReason != null || _getProductDetail == null) { fail(UnavailableReason ?? "GetProductDetail is unavailable"); return; }
            var rest = Service(_restIface);
            if (rest == null) { fail("IAssetStoreRestAPI service is not registered"); return; }
            var ps = _getProductDetail.GetParameters();
            var relay = new CallbackRelay(v => ok(ToDetails(v)), e => fail(DescribeUIError(e)));
            _getProductDetail.Invoke(rest, new[] { (object)productId, relay.As(ps[1].ParameterType), relay.AsError(ps[2].ParameterType) });
        }

        private static AssetStoreProductDetails ToDetails(object p)
        {
            var d = new AssetStoreProductDetails();
            if (p == null) return d;
            d.ProductId = ToLong(Field(p, "productId"));
            d.VersionId = ToLong(Field(p, "versionId"));
            d.DisplayName = Field(p, "displayName") as string;
            d.PackageName = Field(p, "packageName") as string;
            d.PublisherName = Field(p, "publisherName") as string;
            d.Category = Field(p, "category") as string;
            d.Version = Field(p, "versionString") as string;
            d.PublishedDate = Field(p, "publishedDate") as string;
            d.FirstPublishedDate = Field(p, "firstPublishedDate") as string;
            d.State = Field(p, "state") as string;
            d.Description = Field(p, "description") as string;
            d.PublishNotes = Field(p, "publishNotes") as string;
            d.ProductUrl = Field(p, "assetStoreProductUrl") as string;
            d.PublisherUrl = Field(p, "assetStorePublisherUrl") as string;
            if (Field(p, "supportedVersions") is IEnumerable versions)
                foreach (var v in versions) if (v != null) d.SupportedVersions.Add(v.ToString());
            if (Field(p, "sizeInfos") is IEnumerable sizes)
                foreach (var s in sizes)
                {
                    if (s == null) continue;
                    d.Sizes.Add(new AssetStoreSizeInfo
                    {
                        DownloadSize = ToULong(Field(s, "downloadSize")),
                        AssetCount = ToULong(Field(s, "assetCount")),
                        SupportedUnityVersion = s.GetType().GetProperty("supportedUnityVersion", AnyInstance)?.GetValue(s)?.ToString()
                    });
                }
            return d;
        }

        // ─── downloads ────────────────────────────────────────────────

        public bool StartDownload(long productId, out string error)
        {
            error = null;
            if (!CanDownload) { error = UnavailableReason ?? "IAssetStoreDownloadManager.Download is unavailable"; return false; }
            var manager = Service(_downloadIface);
            if (manager == null) { error = "IAssetStoreDownloadManager service is not registered"; return false; }
            HookErrors(manager);
            lock (_lastErrors) _lastErrors.Remove(productId);
            var started = _download.Invoke(manager, new object[] { new[] { productId } });
            if (started is bool b && !b)
            {
                error = LastDownloadError(productId) ?? "The editor refused to start the download (check manage_asset_store {action:\"download_status\", productId} and read_console).";
                return false;
            }
            return true;
        }

        public AssetStoreDownloadSnapshot GetDownload(long productId)
        {
            if (!CanDownload) return null;
            var manager = Service(_downloadIface);
            if (manager == null) return null;
            var op = _getDownloadOperation.Invoke(manager, new object[] { (long?)productId });
            return op == null ? null : Snapshot(op);
        }

        public List<AssetStoreDownloadSnapshot> ListDownloads()
        {
            var list = new List<AssetStoreDownloadSnapshot>();
            if (!CanDownload || _downloadOperations == null) return list;
            var manager = Service(_downloadIface);
            if (manager == null || !_downloadOperations.DeclaringType.IsInstanceOfType(manager)) return list;
            if (_downloadOperations.GetValue(manager) is IDictionary ops)
                foreach (var op in ops.Values) if (op != null) list.Add(Snapshot(op));
            return list;
        }

        public bool AbortDownload(long productId, out string error)
        {
            error = null;
            if (!CanDownload || _abortDownload == null) { error = UnavailableReason ?? "IAssetStoreDownloadManager.AbortDownload is unavailable"; return false; }
            var manager = Service(_downloadIface);
            if (manager == null) { error = "IAssetStoreDownloadManager service is not registered"; return false; }
            _abortDownload.Invoke(manager, new object[] { (long?)productId });
            return true;
        }

        public string LastDownloadError(long productId)
        {
            lock (_lastErrors) return _lastErrors.TryGetValue(productId, out var e) ? e : (_lastErrors.TryGetValue(0, out var any) ? any : null);
        }

        private void HookErrors(object manager)
        {
            if (_errorHooked) return;
            _errorHooked = true;
            try
            {
                var ev = _downloadIface.GetEvent("onDownloadError");
                if (ev == null) return;
                var relay = new CallbackRelay2((op, err) =>
                {
                    var id = op == null ? 0 : ToLong(op.GetType().GetProperty("productId", AnyInstance)?.GetValue(op));
                    lock (_lastErrors) _lastErrors[id] = DescribeUIError(err);
                });
                ev.AddEventHandler(manager, relay.As(ev.EventHandlerType));
            }
            catch { /* error capture is best-effort; download_status still reports the operation's errorMessage */ }
        }

        private static AssetStoreDownloadSnapshot Snapshot(object op)
        {
            var t = op.GetType();
            object Prop(string n) { try { return t.GetProperty(n, AnyInstance)?.GetValue(op); } catch { return null; } }
            var s = new AssetStoreDownloadSnapshot
            {
                ProductId = ToLong(Prop("productId")),
                State = Prop("state")?.ToString(),
                Progress = Prop("progressPercentage") is float f ? f : 0f,
                ErrorMessage = Prop("errorMessage") as string,
                PackagePath = Prop("packageNewPath") as string,
                InProgress = Prop("isInProgress") is bool ip && ip,
                Paused = Prop("isInPause") is bool pp && pp,
                DownloadedBytes = ToULong(Field(op, "m_DownloadedBytes")),
                TotalBytes = ToULong(Field(op, "m_TotalBytes"))
            };
            if (string.IsNullOrEmpty(s.PackagePath)) s.PackagePath = Prop("packageOldPath") as string;
            return s;
        }

        // ─── helpers ──────────────────────────────────────────────────

        private static object Field(object o, string name)
        {
            if (o == null) return null;
            try
            {
                var t = o.GetType();
                var f = t.GetField(name, AnyInstance);
                if (f != null) return f.GetValue(o);
                return t.GetProperty(name, AnyInstance)?.GetValue(o);
            }
            catch { return null; }
        }

        private static long ToLong(object v)
        {
            try { return v == null ? 0 : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static ulong ToULong(object v)
        {
            try { return v == null ? 0 : Convert.ToUInt64(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        /// <summary>UIError → "message (errorCode)"; never includes request URLs or headers.</summary>
        internal static string DescribeUIError(object err)
        {
            if (err == null) return "unknown error";
            if (err is string s) return s;
            var t = err.GetType();
            var msg = t.GetProperty("message", AnyInstance)?.GetValue(err) as string;
            var code = t.GetProperty("errorCode", AnyInstance)?.GetValue(err)?.ToString();
            if (string.IsNullOrEmpty(msg)) msg = err.ToString();
            // Some service errors embed an exception's stack trace: keep the first line only.
            var nl = msg.IndexOfAny(new[] { '\r', '\n' });
            if (nl > 0) msg = msg.Substring(0, nl).TrimEnd();
            return string.IsNullOrEmpty(code) ? msg : msg + " (" + code + ")";
        }

        /// <summary>
        /// Bridges Action&lt;InternalType&gt; callbacks: a delegate of the internal type is bound to an
        /// object-typed method (reference-type parameter contravariance in Delegate.CreateDelegate).
        /// </summary>
        private sealed class CallbackRelay
        {
            private readonly Action<object> _ok;
            private readonly Action<object> _fail;
            public CallbackRelay(Action<object> ok, Action<object> fail) { _ok = ok; _fail = fail; }
            public void OnOk(object v) => _ok(v);
            public void OnFail(object e) => _fail(e);
            public Delegate As(Type delegateType) => Delegate.CreateDelegate(delegateType, this, typeof(CallbackRelay).GetMethod(nameof(OnOk)));
            public Delegate AsError(Type delegateType) => Delegate.CreateDelegate(delegateType, this, typeof(CallbackRelay).GetMethod(nameof(OnFail)));
        }

        private sealed class CallbackRelay2
        {
            private readonly Action<object, object> _cb;
            public CallbackRelay2(Action<object, object> cb) { _cb = cb; }
            public void On(object a, object b) => _cb(a, b);
            public Delegate As(Type delegateType) => Delegate.CreateDelegate(delegateType, this, typeof(CallbackRelay2).GetMethod(nameof(On)));
        }
    }
}

#endif
