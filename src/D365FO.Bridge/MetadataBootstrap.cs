// <copyright file="MetadataBootstrap.cs" company="d365fo-cli contributors">
// MIT
// </copyright>

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

namespace D365FO.Bridge
{
    /// <summary>
    /// Late-bound accessor for Microsoft's <c>IMetadataProvider</c> stack.
    /// Resolves the Microsoft.Dynamics.AX.Metadata.* assemblies from the
    /// configured <c>D365FO_BIN_PATH</c> (or <c>D365FO_PACKAGES_PATH\bin</c>)
    /// at runtime, so this net48 console exe can be built on a workstation
    /// without the D365FO assemblies available and only actually wire up to
    /// them on a real VM.
    /// </summary>
    internal static class MetadataBootstrap
    {
        private static readonly object _lock = new object();
        private static bool _resolverInstalled;
        private static string _binPath;
        private static string _packagesPath;
        private static string[] _customPackagesPaths = new string[0];

        // Cached reflection artefacts per logical provider instance.
        private static object _provider; // IMetadataProvider
        private static string _lastError;
        private static string[] _readOnlyPackagesPaths = new string[0];
        private static Assembly _storage;
        // Only used when read-only roots are configured, see GetWriteProvider.
        private static object _writeProvider;

        internal static string BinPath { get { return _binPath; } }
        internal static string PackagesPath { get { return _packagesPath; } }
        internal static string LastError { get { return _lastError; } }
        internal static bool IsLoaded { get { return _provider != null; } }

        /// <summary>
        /// Ensure the assembly-resolve hook is installed and the metadata
        /// provider instantiated. Returns true on success, stores a descriptive
        /// error in <see cref="LastError"/> on failure. Safe to call repeatedly
        /// — only the first call pays the reflection cost.
        /// </summary>
        internal static bool TryInitialize()
        {
            if (_provider != null) return true;
            lock (_lock)
            {
                if (_provider != null) return true;
                _lastError = null;

                _binPath = ResolveBinPath(out _packagesPath);
                _readOnlyPackagesPaths = SplitPaths(Environment.GetEnvironmentVariable("D365FO_ADDITIONAL_METADATA_PATHS"));
                _customPackagesPaths = ResolveCustomPackagesPaths()
                    .Where(p => !IsReadOnlyRoot(p))
                    .ToArray();
                if (string.IsNullOrEmpty(_binPath) || !Directory.Exists(_binPath))
                {
                    _lastError = "D365FO_BIN_PATH (or D365FO_PACKAGES_PATH\\bin) is not set or does not exist.";
                    return false;
                }

                if (!_resolverInstalled)
                {
                    AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
                    _resolverInstalled = true;
                }

                try
                {
                    var storage = Assembly.LoadFrom(Path.Combine(_binPath, "Microsoft.Dynamics.AX.Metadata.Storage.dll"));
                    _storage = storage;
                    _provider = CreateProvider(storage, EnumerateMetadataRoots(), _readOnlyPackagesPaths.Length > 0);
                    if (_provider == null)
                    {
                        _lastError = "MetadataProviderFactory did not return a provider.";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    _lastError = ex.GetType().Name + ": " + ex.Message;
                    _provider = null;
                    return false;
                }
            }
        }

        /// <summary>
        /// The provider writes go through: the reading one, unless read-only roots are configured.
        /// </summary>
        /// <remarks>
        /// A provider opened for writing creates an empty <c>XppMetadata</c> folder in every package
        /// of its roots. So with read-only roots, reads use a provider in read-only mode over
        /// everything, and writes use a second one that does not have those roots.
        /// </remarks>
        private static object GetWriteProvider()
        {
            if (!TryInitialize()) return null;
            if (_readOnlyPackagesPaths.Length == 0) return _provider;
            lock (_lock)
            {
                if (_writeProvider == null)
                {
                    _writeProvider = CreateProvider(_storage, EnumerateMetadataRoots().Where(r => !IsReadOnlyRoot(r)), readOnly: false);
                }
                return _writeProvider;
            }
        }

        private static bool IsReadOnlyRoot(string path)
        {
            return _readOnlyPackagesPaths.Any(r => string.Equals(
                r.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Return the cached <c>IMetadataProvider</c> or null.</summary>
        internal static object GetProvider()
        {
            return TryInitialize() ? _provider : null;
        }

        /// <summary>
        /// Expose runtime diagnostics as a JSON object — consumed by the
        /// <c>ping</c> JSON-RPC method.
        /// </summary>
        internal static JsonObject Diagnostics()
        {
            TryInitialize();
            return new JsonObject
            {
                ["loaded"] = _provider != null,
                ["binPath"] = _binPath ?? string.Empty,
                ["packagesPath"] = _packagesPath ?? string.Empty,
                ["customPackagesPaths"] = string.Join(";", _customPackagesPaths),
                ["readOnlyPackagesPaths"] = string.Join(";", _readOnlyPackagesPaths),
                ["error"] = _lastError ?? string.Empty,
            };
        }

        private static string ResolveBinPath(out string packagesPath)
        {
            packagesPath = Environment.GetEnvironmentVariable("D365FO_PACKAGES_PATH");
            var bin = Environment.GetEnvironmentVariable("D365FO_BIN_PATH");
            if (string.IsNullOrEmpty(bin) && !string.IsNullOrEmpty(packagesPath))
            {
                bin = Path.Combine(packagesPath, "bin");
            }
            return bin;
        }

        /// <summary>
        /// Additional custom-model roots forwarded by the CLI through
        /// <c>D365FO_CUSTOM_PACKAGES_PATH</c> (comma/semicolon separated). On a
        /// UDE these hold the user's custom models, which live outside the
        /// platform PackagesLocalDirectory — without adding them to the provider
        /// the model would be invisible to <c>--install-to</c>.
        /// </summary>
        private static string[] ResolveCustomPackagesPaths()
        {
            // D365FO_EXTRA_PACKAGES_PATH is the deprecated pre-rename name; honored
            // as a fallback so a standalone bridge daemon still picks up custom roots.
            var raw = Environment.GetEnvironmentVariable("D365FO_CUSTOM_PACKAGES_PATH");
            if (string.IsNullOrWhiteSpace(raw))
                raw = Environment.GetEnvironmentVariable("D365FO_EXTRA_PACKAGES_PATH");
            return SplitPaths(raw);
        }

        private static string[] SplitPaths(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new string[0];
            var parts = raw.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new System.Collections.Generic.List<string>(parts.Length);
            foreach (var p in parts)
            {
                var trimmed = p.Trim();
                if (trimmed.Length > 0) list.Add(trimmed);
            }
            return list.ToArray();
        }

        /// <summary>
        /// All metadata roots to register with the provider, in priority order:
        /// the primary <c>D365FO_PACKAGES_PATH</c> first, then each custom root,
        /// then each read-only one.
        /// Empty entries and case-insensitive duplicates are skipped.
        /// </summary>
        private static System.Collections.Generic.IEnumerable<string> EnumerateMetadataRoots()
        {
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(_packagesPath) && seen.Add(_packagesPath))
            {
                yield return _packagesPath;
            }
            foreach (var custom in _customPackagesPaths.Concat(_readOnlyPackagesPaths))
            {
                if (!string.IsNullOrEmpty(custom) && seen.Add(custom))
                {
                    yield return custom;
                }
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            if (string.IsNullOrEmpty(_binPath)) return null;
            try
            {
                var name = new AssemblyName(args.Name).Name + ".dll";
                var path = Path.Combine(_binPath, name);
                if (File.Exists(path))
                {
                    return Assembly.LoadFrom(path);
                }
            }
            catch
            {
                // swallow — the resolver returning null lets the CLR try other handlers.
            }
            return null;
        }

        /// <summary>
        /// Late-bound equivalent of:
        /// <code>
        /// var config = new DiskProviderConfiguration();
        /// config.AddMetadataPath(packagesPath); // or AddXppMetadataFolder
        /// return new MetadataProviderFactory().CreateRuntimeProviderWithExtensions(config);
        /// </code>
        /// Falls back through a few factory method names to cope with minor
        /// API drift between D365FO platform updates.
        /// </summary>
        private static object CreateProvider(Assembly storage, System.Collections.Generic.IEnumerable<string> roots, bool readOnly)
        {
            var factoryType = storage.GetType("Microsoft.Dynamics.AX.Metadata.Storage.MetadataProviderFactory");
            var configType = storage.GetType("Microsoft.Dynamics.AX.Metadata.Storage.DiskProvider.DiskProviderConfiguration");
            if (factoryType == null || configType == null)
            {
                throw new InvalidOperationException("MetadataProviderFactory / DiskProviderConfiguration types were not found in Microsoft.Dynamics.AX.Metadata.Storage.dll.");
            }

            var config = CreateConfig(configType);

            // Add every package root: the primary PackagesLocalDirectory plus
            // any custom-model roots (UDE dual-folder setups). All of them must
            // be registered with the provider, otherwise models that live only
            // under a custom root cannot be resolved by `--install-to`.
            var addMethod = configType.GetMethod("AddMetadataPath", new[] { typeof(string) });
            object metadataPathsList = null;
            if (addMethod == null)
            {
                var prop = configType.GetProperty("MetadataPaths");
                metadataPathsList = prop != null ? prop.GetValue(config) : null;
            }

            if (readOnly)
            {
                var flag = configType.GetProperty("ReadOnly");
                if (flag == null || !flag.CanWrite)
                {
                    throw new MissingMemberException("DiskProviderConfiguration has no ReadOnly property, so the read-only roots cannot be opened without writing to them.");
                }
                flag.SetValue(config, true);
            }

            foreach (var root in roots)
            {
                if (addMethod != null)
                {
                    addMethod.Invoke(config, new object[] { root });
                }
                else if (metadataPathsList != null)
                {
                    var addItem = metadataPathsList.GetType().GetMethod("Add", new[] { typeof(string) });
                    if (addItem != null) addItem.Invoke(metadataPathsList, new object[] { root });
                }
            }

            var factory = Activator.CreateInstance(factoryType);

            // Preferred order: CreateRuntimeProviderWithExtensions (overlay +
            // extension merge, matches what Visual Studio shows), then
            // CreateRuntimeProvider, then CreateDiskProvider as last resort.
            foreach (var methodName in new[] { "CreateRuntimeProviderWithExtensions", "CreateRuntimeProvider", "CreateDiskProvider" })
            {
                var m = factoryType.GetMethod(methodName, new[] { configType });
                if (m != null)
                {
                    return m.Invoke(factory, new object[] { config });
                }
            }

            throw new MissingMethodException("MetadataProviderFactory has no known Create*Provider(DiskProviderConfiguration) method.");
        }

        /// <summary>
        /// Cope with both <c>DiskProviderConfiguration()</c> (older PUs) and
        /// <c>DiskProviderConfiguration(string packageRoot)</c> signatures.
        /// </summary>
        private static object CreateConfig(Type configType)
        {
            // Try parameterless first — it's the most stable shape across PUs.
            var noArg = configType.GetConstructor(Type.EmptyTypes);
            if (noArg != null) return noArg.Invoke(null);

            var stringCtor = configType.GetConstructor(new[] { typeof(string) });
            if (stringCtor != null) return stringCtor.Invoke(new object[] { _packagesPath ?? _binPath });

            // Fallback: first public ctor, filled with nulls/defaults.
            var anyCtor = configType.GetConstructors()[0];
            var args = new object[anyCtor.GetParameters().Length];
            for (int i = 0; i < args.Length; i++)
            {
                var pt = anyCtor.GetParameters()[i].ParameterType;
                args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            }
            return anyCtor.Invoke(args);
        }

        /// <summary>
        /// Read a single <c>Ax*</c> artefact through the provider collection
        /// named by <paramref name="collectionName"/> (e.g. "Classes",
        /// "Tables"). Returns the Ax object or null when not found.
        /// </summary>
        internal static object ReadArtifact(string collectionName, string name)
        {
            var provider = GetProvider();
            if (provider == null) return null;
            var coll = provider.GetType().GetProperty(collectionName)?.GetValue(provider);
            if (coll == null) return null;
            var read = coll.GetType().GetMethod("Read", new[] { typeof(string) });
            if (read == null) return null;
            try
            {
                return read.Invoke(coll, new object[] { name });
            }
            catch (TargetInvocationException tex)
            {
                // Provider raises TypeLoadException / FileNotFoundException
                // for missing artefacts on some SKUs — treat as "not found".
                _lastError = tex.InnerException?.Message ?? tex.Message;
                return null;
            }
        }

        /// <summary>
        /// Kernel-level fallback for system enums that are compiled into the
        /// X++ runtime assemblies (e.g. <c>NoYes</c>, <c>Exists</c>, the
        /// <c>Microsoft.Dynamics.Ax.Xpp.*</c> types). We probe the typical
        /// Xpp support assemblies and, if the type is a CLR enum, materialise
        /// a synthetic JsonObject that mirrors the shape an AxEnum would
        /// produce — just enough for agent prompts.
        /// </summary>
        internal static JsonObject TryResolveKernelEnum(string name)
        {
            if (string.IsNullOrEmpty(_binPath)) return null;
            var candidates = new[]
            {
                "Microsoft.Dynamics.AX.Xpp.Support.dll",
                "Microsoft.Dynamics.AX.Xpp.AxShared.dll",
                "Microsoft.Dynamics.AX.Xpp.Redirect.dll",
            };
            foreach (var dll in candidates)
            {
                var path = Path.Combine(_binPath, dll);
                if (!File.Exists(path)) continue;
                Assembly asm;
                try { asm = Assembly.LoadFrom(path); }
                catch { continue; }

                // Try the XPP primary namespace and a generic scan as a
                // fallback — some enums live under nested namespaces. X++ names
                // are case-insensitive, so `noyes` must find NoYes as well.
                var t = asm.GetType("Microsoft.Dynamics.Ax.Xpp." + name, false, true)
                        ?? asm.GetType("Microsoft.Dynamics.AX.Xpp." + name, false, true);
                if (t == null || !t.IsEnum)
                {
                    t = null;
                    foreach (var et in asm.GetExportedTypes())
                    {
                        if (et.IsEnum && string.Equals(et.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            t = et;
                            break;
                        }
                    }
                }
                if (t == null || !t.IsEnum) continue;

                var values = new System.Text.Json.Nodes.JsonArray();
                foreach (var v in Enum.GetValues(t))
                {
                    values.Add(new System.Text.Json.Nodes.JsonObject
                    {
                        ["Name"]  = v.ToString(),
                        ["Value"] = Convert.ToInt32(v).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
                }
                return new System.Text.Json.Nodes.JsonObject
                {
                    ["Name"]             = t.Name,
                    ["EnumValues"]       = values,
                    ["IsKernelEnum"]     = "True",
                    ["ClrType"]          = t.FullName,
                    ["ClrAssembly"]      = asm.GetName().Name,
                };
            }
            return null;
        }

        /// <summary>
        /// Collection metadata: the short provider-collection name ("Classes"),
        /// the matching MetaModel type name ("AxClass"), and the assembly that
        /// ships it (Microsoft.Dynamics.AX.Metadata.dll).
        /// </summary>
        /// <remarks>
        /// The extension kinds below are what lets a write target
        /// <c>&lt;Target&gt;.&lt;Suffix&gt;</c> instead of the base object — the
        /// extension-fallback path <c>D365FO.Core.Bridge.ObjectModifyEngine</c> takes when
        /// the base object lives in a model this installation may not modify (a
        /// Microsoft or ISV model). Every entry is resolved reflectively against the
        /// live <c>IMetadataProvider</c>, so a collection this build of the platform does
        /// not expose degrades to a <c>"&lt;collection&gt; provider not exposed"</c> error
        /// rather than a crash (see <see cref="SaveArtifact"/>).
        /// </remarks>
        /// <remarks>
        /// Both tables come from <see cref="D365FO.Core.ObjectTypes.ObjectTypeRegistry"/>
        /// (shared-compiled into this net48 process): every kind whose registry entry names a
        /// provider collection. Abstract roots — <c>AxEdt</c>, <c>AxEdtExtension</c> — resolve
        /// here to the abstract base on purpose; the concrete subtype
        /// (<c>AxEdtStringExtension</c>, …) comes from the input XML's root element or
        /// <c>xsi:type</c>, which <see cref="Handlers.WriteArtifact"/> already handles.
        /// </remarks>
        internal static readonly System.Collections.Generic.Dictionary<string, string> KindToCollection =
            D365FO.Core.ObjectTypes.ObjectTypeRegistry.BridgeCollections();

        private const string MetaModelNs = "Microsoft.Dynamics.AX.Metadata.MetaModel.";

        private static readonly System.Collections.Generic.Dictionary<string, string> KindToTypeName =
            D365FO.Core.ObjectTypes.ObjectTypeRegistry.BridgeMetaModelTypes(MetaModelNs);

        /// <summary>
        /// Look up the <c>AxClass</c>/<c>AxTable</c>/... Type from the loaded
        /// Microsoft.Dynamics.AX.Metadata assembly, for use with reflection-based
        /// construction and XmlSerializer-based deserialization.
        /// </summary>
        internal static Type GetMetaModelType(string kind)
        {
            if (!KindToTypeName.TryGetValue(kind, out var typeName)) return null;
            return ResolveMetaModelType(typeName);
        }

        /// <summary>
        /// Look up a concrete MetaModel type by its short class name (e.g.
        /// <c>AxEdtString</c>). Used when the input XML's root element pins
        /// the precise subtype — the abstract <c>AxEdt</c> base cannot be
        /// constructed or deserialized.
        /// </summary>
        internal static Type GetMetaModelTypeByShortName(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return null;
            return ResolveMetaModelType("Microsoft.Dynamics.AX.Metadata.MetaModel." + shortName);
        }

        private static Type ResolveMetaModelType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                var t = asm.GetType(typeName, false);
                if (t != null) return t;
            }
            // Force-load if not present yet.
            try
            {
                var meta = Assembly.LoadFrom(Path.Combine(_binPath, "Microsoft.Dynamics.AX.Metadata.dll"));
                return meta.GetType(typeName, false);
            }
            catch { return null; }
        }

        /// <summary>
        /// Resolve the on-disk folder that owns <paramref name="modelName"/>
        /// according to <c>ModelManifest.GetFolderForModel</c>. Returns null
        /// and fills <paramref name="error"/> when the model is unknown.
        /// </summary>
        internal static string GetModelFolder(string modelName, out string error)
        {
            error = null;
            var info = ReadModelInfo(modelName);
            if (info == null) { error = "MODEL_NOT_FOUND"; return null; }
            var provider = GetProvider();
            var mm = provider?.GetType().GetProperty("ModelManifest")?.GetValue(provider);
            if (mm == null) { error = "MANIFEST_UNAVAILABLE"; return null; }
            var get = mm.GetType().GetMethod("GetFolderForModel", new[] { info.GetType().GetInterface("IModelReference") ?? info.GetType() });
            if (get == null)
            {
                // Try any overload.
                foreach (var m in mm.GetType().GetMethods())
                {
                    if (m.Name == "GetFolderForModel" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsAssignableFrom(info.GetType()))
                    {
                        get = m; break;
                    }
                }
            }
            if (get == null) { error = "GET_FOLDER_NOT_FOUND"; return null; }
            try
            {
                return (string)get.Invoke(mm, new object[] { info });
            }
            catch (TargetInvocationException tex)
            {
                error = tex.InnerException?.Message ?? tex.Message;
                return null;
            }
        }

        /// <summary>
        /// Load a <c>ModelInfo</c> for the given model name (as surfaced in
        /// <c>Descriptor\Model.xml</c>). Returns null when unknown.
        /// </summary>
        internal static object ReadModelInfo(string modelName)
        {
            var provider = GetProvider();
            if (provider == null) return null;
            var mm = provider.GetType().GetProperty("ModelManifest")?.GetValue(provider);
            if (mm == null) return null;
            var read = mm.GetType().GetMethod("Read", new[] { typeof(string) });
            if (read == null) return null;
            try { return read.Invoke(mm, new object[] { modelName }); }
            catch (TargetInvocationException tex)
            {
                _lastError = tex.InnerException?.Message ?? tex.Message;
                return null;
            }
        }

        /// <summary>
        /// Build a <c>ModelSaveInfo</c> from a <c>ModelInfo</c> — prefers the
        /// <c>.ctor(IModelReference)</c> shape, falls back to parameterless ctor
        /// plus property-copy.
        /// </summary>
        internal static object BuildModelSaveInfo(object modelInfo)
        {
            if (modelInfo == null) return null;
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            Type saveInfoType = null;
            foreach (var asm in assemblies)
            {
                saveInfoType = asm.GetType("Microsoft.Dynamics.AX.Metadata.MetaModel.ModelSaveInfo", false);
                if (saveInfoType != null) break;
            }
            if (saveInfoType == null) return null;

            // ctor(IModelReference) — ModelInfo implements IModelReference.
            foreach (var ctor in saveInfoType.GetConstructors())
            {
                var ps = ctor.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(modelInfo.GetType()))
                {
                    return ctor.Invoke(new object[] { modelInfo });
                }
            }

            // Fallback: parameterless + copy Name/Id/Layer/SequenceId from ModelInfo.
            var def = saveInfoType.GetConstructor(Type.EmptyTypes);
            if (def == null) return null;
            var si = def.Invoke(null);
            CopyProp(modelInfo, si, "Name");
            CopyProp(modelInfo, si, "Id");
            CopyProp(modelInfo, si, "Layer");
            CopyProp(modelInfo, si, "SequenceId");
            return si;
        }

        private static void CopyProp(object src, object dst, string name)
        {
            var sp = src.GetType().GetProperty(name);
            var dp = dst.GetType().GetProperty(name);
            if (sp == null || dp == null || !dp.CanWrite) return;
            try { dp.SetValue(dst, sp.GetValue(src)); } catch { }
        }

        /// <summary>
        /// Perform a write operation (<c>Create</c>, <c>Update</c>, or
        /// <c>Delete</c>) on the collection matching <paramref name="kind"/>.
        /// For Create/Update, the <c>AxClass</c>/<c>AxTable</c>/etc instance
        /// must be provided in <paramref name="axInstance"/>. For Delete, the
        /// name is passed in <paramref name="nameForDelete"/> and
        /// <paramref name="axInstance"/> is ignored.
        /// Returns (true, null) on success; (false, message) on failure.
        /// </summary>
        internal static (bool ok, string error) SaveArtifact(string kind, string op, object axInstance, string nameForDelete, object modelSaveInfo)
        {
            if (!KindToCollection.TryGetValue(kind, out var collectionName))
            {
                return (false, "Unknown kind: " + kind);
            }
            var provider = GetWriteProvider();
            if (provider == null) return (false, _lastError ?? "provider unavailable");
            var coll = provider.GetType().GetProperty(collectionName)?.GetValue(provider);
            if (coll == null) return (false, collectionName + " provider not exposed");

            MethodInfo m;
            object[] callArgs;
            if (string.Equals(op, "delete", StringComparison.OrdinalIgnoreCase))
            {
                m = coll.GetType().GetMethod("Delete", new[] { typeof(string), modelSaveInfo.GetType() });
                callArgs = new[] { (object)nameForDelete, modelSaveInfo };
            }
            else
            {
                var methodName = string.Equals(op, "update", StringComparison.OrdinalIgnoreCase) ? "Update" : "Create";
                m = coll.GetType().GetMethod(methodName, new[] { axInstance.GetType(), modelSaveInfo.GetType() });
                callArgs = new[] { axInstance, modelSaveInfo };
            }
            if (m == null)
            {
                return (false, op + " method not found on " + collectionName);
            }
            try
            {
                m.Invoke(coll, callArgs);
                if (_writeProvider != null)
                {
                    // The reading provider did not make this change, so it may answer from its cache.
                    lock (_lock) _provider = CreateProvider(_storage, EnumerateMetadataRoots(), readOnly: true);
                }
                return (true, null);
            }
            catch (TargetInvocationException tex)
            {
                var inner = tex.InnerException ?? tex;
                return (false, inner.GetType().Name + ": " + inner.Message);
            }
            catch (Exception ex)
            {
                return (false, ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Enumerate all names in a provider collection (e.g. "Classes").
        /// Returns an empty list on failure.
        /// </summary>
        internal static System.Collections.Generic.List<string> ListNames(string collectionName)
        {
            var result = new System.Collections.Generic.List<string>();
            var provider = GetProvider();
            if (provider == null) return result;
            var coll = provider.GetType().GetProperty(collectionName)?.GetValue(provider);
            if (coll == null) return result;
            var listNames = coll.GetType().GetMethod("ListObjectNames", Type.EmptyTypes)
                           ?? coll.GetType().GetMethod("ListNames", Type.EmptyTypes);
            if (listNames == null) return result;
            try
            {
                var enumerable = listNames.Invoke(coll, null) as System.Collections.IEnumerable;
                if (enumerable == null) return result;
                foreach (var s in enumerable) result.Add(s?.ToString());
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
            }
            return result;
        }
    }
}
