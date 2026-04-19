using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

using ModuleManager.Collections;
using ModuleManager.Logging;
using ModuleManager.Extensions;
using ModuleManager.Threading;
using ModuleManager.Tags;
using ModuleManager.Patches;
using ModuleManager.Progress;
using NodeStack = ModuleManager.Collections.ImmutableStack<ConfigNode>;

using static ModuleManager.FilePathRepository;

namespace ModuleManager
{
    public class MMPatchLoader
    {
        private const string PHYSICS_NODE_NAME = "PHYSICSGLOBALS";
        private const string TECH_TREE_NODE_NAME = "TechTree";

        public string status = "";

        public string errors = "";

        public static bool keepPartDB = false;

        private static readonly KeyValueCache<string, Regex> regexCache = new KeyValueCache<string, Regex>();

        private string configSha;
        private readonly Dictionary<string, string> filesSha = new Dictionary<string, string>();
        private string runReportLine = "Execution Report | Outcome: Pending | Scenario: Unknown | Patches Applied: Unknown";
        private int lastCachedPatchedNodeCount = -1;

        // Represents the current state of the cache after validation
        private class CacheStatus
        {
            public bool IsValid { get; set; }
            public List<string> AddedFiles { get; set; } = new List<string>();
            public List<string> ModifiedFiles { get; set; } = new List<string>();
            public List<string> DeletedFiles { get; set; } = new List<string>();
            public string Summary { get; set; } = "metadata unavailable";
            public string NextAction { get; set; } = "full patch";

            // True if cache can be used as baseline for incremental patching
            public bool CanUseIncrementalPatching => IsValid && (AddedFiles.Count > 0 || ModifiedFiles.Count > 0 || DeletedFiles.Count > 0);
            
            // True if there are any changes at all
            public bool HasChanges => AddedFiles.Count > 0 || ModifiedFiles.Count > 0 || DeletedFiles.Count > 0;
        }

        private const int STATUS_UPDATE_INVERVAL_MS = 33;

        private readonly IEnumerable<ModListGenerator.ModAddedByAssembly> modsAddedByAssemblies;
        private readonly IBasicLogger logger;

        public static void AddPostPatchCallback(ModuleManagerPostPatchCallback callback)
        {
            PostPatchLoader.AddPostPatchCallback(callback);
        }

        public MMPatchLoader(IEnumerable<ModListGenerator.ModAddedByAssembly> modsAddedByAssemblies, IBasicLogger logger)
        {
            this.modsAddedByAssemblies = modsAddedByAssemblies ?? throw new ArgumentNullException(nameof(modsAddedByAssemblies));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public IEnumerable<IProtoUrlConfig> Run()
        {
            Stopwatch patchSw = new Stopwatch();
            patchSw.Start();
            runReportLine = BuildRunReport("Pending", "Unknown", "Patches Applied: Unknown");

            status = "Checking cache";
            logger.Info(status);

            CacheStatus cacheStatus = new CacheStatus();
            try
            {
                cacheStatus = CheckCache();
                status = "Cache check done: " + cacheStatus.Summary + " -> " + cacheStatus.NextAction;
                logger.Info(status);
            }
            catch (Exception ex)
            {
                logger.Exception("Exception while checking cache", ex);
                status = "Cache check failed -> full patch";
                logger.Warning(status);
            }

#if DEBUG
            //cacheStatus.IsValid = false;
#endif

            try
            {
                IEnumerable<IProtoUrlConfig> databaseConfigs = null;

                if (!cacheStatus.IsValid)
                {
                    status = "Cache invalid -> full patch";
                    logger.Info(status);
                    databaseConfigs = FullPatch();
                }
                else if (cacheStatus.CanUseIncrementalPatching)
                {
                    status = "Cache valid with file changes -> incremental patch";
                    logger.Info(status);
                    databaseConfigs = IncrementalPatch(cacheStatus.AddedFiles, cacheStatus.ModifiedFiles, cacheStatus.DeletedFiles);
                }
                else
                {
                    status = "Cache valid and unchanged -> loading cache";
                    logger.Info(status);
                    databaseConfigs = LoadCache();

                    if (File.Exists(patchLogPath))
                    {
                        logger.Info("Dumping patch log");
                        logger.Info("\n#### BEGIN PATCH LOG ####\n\n\n" + File.ReadAllText(patchLogPath) + "\n\n\n#### END PATCH LOG ####");
                    }
                    else
                    {
                        logger.Error("Patch log does not exist: " + patchLogPath);
                    }
                }

                if (KSP.Localization.Localizer.Instance != null)
                    KSP.Localization.Localizer.SwitchToLanguage(KSP.Localization.Localizer.CurrentLanguage);

                logger.Info(status + "\n" + errors);
                return databaseConfigs;
            }
            finally
            {
                // Keep a one-line report in status so it is visible in-game at run end.
                status = runReportLine;
                logger.Info(runReportLine);
                patchSw.Stop();
                logger.Info("Ran in " + ((float)patchSw.ElapsedMilliseconds / 1000).ToString("F3") + "s");
            }
        }

        private static string BuildRunReport(string outcome, string scenario, params string[] fields)
        {
            StringBuilder builder = new StringBuilder("Execution Report");
            builder.Append(" | Outcome: ").Append(outcome);
            builder.Append(" | Scenario: ").Append(scenario);

            if (fields != null)
            {
                foreach (string field in fields)
                {
                    if (!string.IsNullOrWhiteSpace(field))
                    {
                        builder.Append(" | ").Append(field);
                    }
                }
            }

            return builder.ToString();
        }

        private static string GetOutcomeLabel(int errors, int exceptions)
        {
            return (errors > 0 || exceptions > 0) ? "Completed with Errors" : "Success";
        }

        private IEnumerable<IProtoUrlConfig> FullPatch()
        {
            if (!Directory.Exists(logsDirPath)) Directory.CreateDirectory(logsDirPath);
            MessageQueue<ILogMessage> patchLogQueue = new MessageQueue<ILogMessage>();
            QueueLogRunner logRunner = new QueueLogRunner(patchLogQueue);
            ITaskStatus loggingThreadStatus = BackgroundTask.Start(delegate
            {
                using StreamLogger streamLogger = new StreamLogger(new FileStream(patchLogPath, FileMode.Create));
                streamLogger.Info("Log started at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                logRunner.Run(streamLogger);
                streamLogger.Info("Done!");
            });
            IBasicLogger patchLogger = new LogSplitter(logger, new QueueLogger(patchLogQueue));

            IPatchProgress progress = new PatchProgress(patchLogger);
            status = "Full patch: init";
            patchLogger.Info(status);
            string[] mods = ModListGenerator.GenerateModList(modsAddedByAssemblies, progress, patchLogger).ToArray();
            status = "Full patch: mod list has " + mods.Length + " mod" + (mods.Length != 1 ? "s" : "");
            patchLogger.Info(status);

            // If we don't use the cache then it is best to clean the PartDatabase.cfg
            if (!keepPartDB && File.Exists(partDatabasePath))
                File.Delete(partDatabasePath);

            LoadPhysicsConfig();

            #region Sorting Patches

            status = "Full patch: extracting patches from loaded configs";
            patchLogger.Info(status);

            UrlDir gameData = GameDatabase.Instance.root.children.First(dir => dir.type == UrlDir.DirectoryType.GameData && dir.name == "");
            INeedsChecker needsChecker = new NeedsChecker(mods, gameData, progress, patchLogger);
            ITagListParser tagListParser = new TagListParser(progress);
            IProtoPatchBuilder protoPatchBuilder = new ProtoPatchBuilder(progress);
            IPatchCompiler patchCompiler = new PatchCompiler();
            PatchExtractor extractor = new PatchExtractor(progress, patchLogger, needsChecker, tagListParser, protoPatchBuilder, patchCompiler);

            // Have to convert to an array because we will be removing patches
            var allConfigs = GameDatabase.Instance.root.AllConfigs.ToArray();
            int totalConfigCount = allConfigs.Length;
            int extractionProgressStep = Math.Max(1, totalConfigCount / 20);
            List<IPatch> extractedPatches = new List<IPatch>(totalConfigCount);

            for (int i = 0; i < totalConfigCount; i++)
            {
                IPatch patch = extractor.ExtractPatch(allConfigs[i]);
                if (patch != null)
                    extractedPatches.Add(patch);

                if (i == totalConfigCount - 1 || i % extractionProgressStep == 0)
                {
                    status = "Full patch: extracting patches " + (i + 1) + "/" + totalConfigCount + " (found " + extractedPatches.Count + ")";
                }
            }

            status = "Full patch: extracted " + extractedPatches.Count + " patch" + (extractedPatches.Count != 1 ? "es" : "") + " from " + totalConfigCount + " config" + (totalConfigCount != 1 ? "s" : "");
            patchLogger.Info(status);
            PatchList patchList = new PatchList(mods, extractedPatches, progress);

            #endregion

            #region Applying patches

            status = "Full patch: applying patches";
            patchLogger.Info(status);

            IPass currentPass = null;

            progress.OnPassStarted.Add(delegate (IPass pass)
            {
                currentPass = pass;
                StatusUpdate(progress, currentPass.Name);
            });

            System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();
            stopwatch.Start();

            progress.OnPatchApplied.Add(delegate
            {
                long timeRemaining = STATUS_UPDATE_INVERVAL_MS - stopwatch.ElapsedMilliseconds;
                if (timeRemaining < 0)
                {
                    StatusUpdate(progress, currentPass.Name);
                    stopwatch.Reset();
                    stopwatch.Start();
                }
            });

            PatchApplier applier = new PatchApplier(progress, patchLogger);
            IEnumerable<IProtoUrlConfig> databaseConfigs = applier.ApplyPatches(patchList);

            stopwatch.Stop();
            StatusUpdate(progress);

            patchLogger.Info("Done patching");

            #endregion Applying patches

            #region Saving Cache

            foreach (KeyValuePair<string, int> item in progress.Counter.warningFiles)
            {
                patchLogger.Warning(item.Value + " warning" + (item.Value > 1 ? "s" : "") + " related to GameData/" + item.Key);
            }

            if (progress.Counter.errors > 0 || progress.Counter.exceptions > 0)
            {
                foreach (KeyValuePair<string, int> item in progress.Counter.errorFiles)
                {
                    errors += item.Value + " error" + (item.Value > 1 ? "s" : "") + " related to GameData/" + item.Key
                              + "\n";
                }

                patchLogger.Warning("Patch errors prevent cache creation");
                status = "Full patch done with errors: cache write skipped";
                try
                {
                    if (File.Exists(cachePath))
                        File.Delete(cachePath);
                    if (File.Exists(shaPath))
                        File.Delete(shaPath);
                }
                catch (Exception e)
                {
                    patchLogger.Exception("Exception while deleting stale cache", e);
                }
            }
            else
            {
                status = "Full patch: writing cache";
                patchLogger.Info(status);
                CreateCache(databaseConfigs, progress.Counter.patchedNodes, progress.Counter.patchedNodes);
            }

            StatusUpdate(progress);

            #endregion Saving Cache

            SaveModdedTechTree(databaseConfigs);
            SaveModdedPhysics(databaseConfigs);

            logRunner.RequestStop();

            while (loggingThreadStatus.IsRunning)
            {
                System.Threading.Thread.Sleep(100);
            }

            if (loggingThreadStatus.IsExitedWithError)
            {
                logger.Error("The patching thread threw an exception");
                throw loggingThreadStatus.Exception;
            }

            runReportLine = BuildRunReport(
                GetOutcomeLabel(progress.Counter.errors, progress.Counter.exceptions),
                "Full Patch",
                "Patches Applied: " + progress.Counter.patchedNodes,
                "Warnings: " + progress.Counter.warnings,
                "Errors: " + progress.Counter.errors,
                "Exceptions: " + progress.Counter.exceptions);

            status = "Full patch done";
            logger.Info(status);

            return databaseConfigs;
        }

        private IEnumerable<IProtoUrlConfig> IncrementalPatch(List<string> addedFileUrls, List<string> modifiedFileUrls, List<string> deletedFileUrls)
        {
            status = $"Incremental patch: changes Added={addedFileUrls.Count}, Modified={modifiedFileUrls.Count}, Deleted={deletedFileUrls.Count}";
            logger.Info(status);

            if (!Directory.Exists(logsDirPath)) Directory.CreateDirectory(logsDirPath);
            MessageQueue<ILogMessage> patchLogQueue = new MessageQueue<ILogMessage>();
            QueueLogRunner logRunner = new QueueLogRunner(patchLogQueue);
            ITaskStatus loggingThreadStatus = BackgroundTask.Start(delegate
            {
                using StreamLogger streamLogger = new StreamLogger(new FileStream(patchLogPath, FileMode.Append));
                streamLogger.Info("\n\n=== Incremental patching started at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " ===");
                streamLogger.Info($"Changed files: Added={addedFileUrls.Count}, Modified={modifiedFileUrls.Count}, Deleted={deletedFileUrls.Count}");
                logRunner.Run(streamLogger);
                streamLogger.Info("Done!");
            });
            IBasicLogger patchLogger = new LogSplitter(logger, new QueueLogger(patchLogQueue));

            try
            {
                // Load cached database as baseline
                status = "Incremental patch: loading cache baseline";
                LinkedList<IProtoUrlConfig> databaseConfigs = new LinkedList<IProtoUrlConfig>(LoadCache());
                patchLogger.Info(status + $" ({databaseConfigs.Count} cached entries loaded)");

                // Remove cached entries from modified and deleted files
                HashSet<string> affectedFiles = new HashSet<string>(modifiedFileUrls);
                foreach (var deletedFile in deletedFileUrls)
                    affectedFiles.Add(deletedFile);

                status = "Incremental patch: pruning affected cache entries";
                patchLogger.Info($"Removing {affectedFiles.Count} cached entries from affected files");
                int baselineConfigCount = databaseConfigs.Count;
                var nodesToRemove = databaseConfigs.Where(config => affectedFiles.Contains(config.UrlFile.GetUrlWithExtension())).ToList();
                foreach (var nodeToRemove in nodesToRemove)
                {
                    var node = databaseConfigs.Find(nodeToRemove);
                    if (node != null)
                        databaseConfigs.Remove(node);
                }
                status = "Incremental patch: pruned " + nodesToRemove.Count + "/" + baselineConfigCount + " cache entries";
                patchLogger.Info(status);
                patchLogger.Info($"Cache baseline reduced from {baselineConfigCount} to {databaseConfigs.Count} entries");

                // Now extract and apply patches from modified and new files
                HashSet<string> filesToPatch = new HashSet<string>(addedFileUrls);
                foreach (var modFile in modifiedFileUrls)
                    filesToPatch.Add(modFile);

                status = $"Incremental patch: extracting patches from {filesToPatch.Count} changed file" + (filesToPatch.Count != 1 ? "s" : "");
                patchLogger.Info(status);

                IPatchProgress progress = new PatchProgress(patchLogger);
                string[] mods = ModListGenerator.GenerateModList(modsAddedByAssemblies, progress, patchLogger).ToArray();
                status = "Incremental patch: mod list has " + mods.Length + " mod" + (mods.Length != 1 ? "s" : "");
                patchLogger.Info(status);

                UrlDir gameData = GameDatabase.Instance.root.children.First(dir => dir.type == UrlDir.DirectoryType.GameData && dir.name == "");
                INeedsChecker needsChecker = new NeedsChecker(mods, gameData, progress, patchLogger);
                ITagListParser tagListParser = new TagListParser(progress);
                IProtoPatchBuilder protoPatchBuilder = new ProtoPatchBuilder(progress);
                IPatchCompiler patchCompiler = new PatchCompiler();
                PatchExtractor extractor = new PatchExtractor(progress, patchLogger, needsChecker, tagListParser, protoPatchBuilder, patchCompiler);

                // Extract patches only from changed files
                patchLogger.Info($"Extracting patches from {filesToPatch.Count} changed files");
                var changedConfigs = GameDatabase.Instance.root.AllConfigs
                    .Where(config => filesToPatch.Contains(config.parent.GetUrlWithExtension()))
                    .ToArray();
                int changedConfigCount = changedConfigs.Length;
                int changedExtractionProgressStep = Math.Max(1, changedConfigCount / 20);
                List<IPatch> changedPatches = new List<IPatch>(changedConfigCount);

                for (int i = 0; i < changedConfigCount; i++)
                {
                    IPatch patch = extractor.ExtractPatch(changedConfigs[i]);
                    if (patch != null)
                        changedPatches.Add(patch);

                    if (i == changedConfigCount - 1 || i % changedExtractionProgressStep == 0)
                    {
                        status = "Incremental patch: extracting patches " + (i + 1) + "/" + changedConfigCount + " (found " + changedPatches.Count + ")";
                    }
                }

                status = "Incremental patch: extracted " + changedPatches.Count + " patch" + (changedPatches.Count != 1 ? "es" : "") + " from " + changedConfigCount + " changed config" + (changedConfigCount != 1 ? "s" : "");
                patchLogger.Info(status);

                PatchList patchList = new PatchList(mods, changedPatches, progress);

                IPass currentPass = null;
                progress.OnPassStarted.Add(delegate (IPass pass)
                {
                    currentPass = pass;
                    StatusUpdate(progress, currentPass.Name);
                });

                System.Diagnostics.Stopwatch stopwatch = new System.Diagnostics.Stopwatch();
                stopwatch.Start();

                progress.OnPatchApplied.Add(delegate
                {
                    long timeRemaining = STATUS_UPDATE_INVERVAL_MS - stopwatch.ElapsedMilliseconds;
                    if (timeRemaining < 0)
                    {
                        StatusUpdate(progress, currentPass.Name);
                        stopwatch.Reset();
                        stopwatch.Start();
                    }
                });

                // Apply patches to the filtered database
                status = "Incremental patch: applying " + changedPatches.Count + " patch" + (changedPatches.Count != 1 ? "es" : "") + " to " + databaseConfigs.Count + " cached config entr" + (databaseConfigs.Count == 1 ? "y" : "ies");
                patchLogger.Info(status);
                PatchApplier applier = new PatchApplier(progress, patchLogger);
                IEnumerable<IProtoUrlConfig> patchedConfigs = applier.ApplyPatches(patchList, databaseConfigs);

                stopwatch.Stop();
                StatusUpdate(progress);
                patchLogger.Info("Done incremental patching");

                status = "Incremental patch: writing updated cache";
                patchLogger.Info(status);
                // Preserve the full-patch baseline in fullPatchedNodeCount so it stays
                // consistent with what a fresh full patch would report.
                CreateCache(patchedConfigs, progress.Counter.patchedNodes, lastCachedPatchedNodeCount);

                // Save updated tech tree and physics
                status = "Incremental patch: saving updated TechTree and Physics";
                patchLogger.Info(status);
                SaveModdedTechTree(patchedConfigs);
                SaveModdedPhysics(patchedConfigs);

                logRunner.RequestStop();

                while (loggingThreadStatus.IsRunning)
                {
                    System.Threading.Thread.Sleep(100);
                }

                if (loggingThreadStatus.IsExitedWithError)
                {
                    logger.Error("The incremental patching thread threw an exception");
                    throw loggingThreadStatus.Exception;
                }

                runReportLine = BuildRunReport(
                    GetOutcomeLabel(progress.Counter.errors, progress.Counter.exceptions),
                    "Incremental Patch",
                    "Patches Applied: " + (lastCachedPatchedNodeCount >= 0 ? lastCachedPatchedNodeCount.ToString() : "Unknown"),
                    "This Run: " + progress.Counter.patchedNodes,
                    "Warnings: " + progress.Counter.warnings,
                    "Errors: " + progress.Counter.errors,
                    "Exceptions: " + progress.Counter.exceptions);

                status = "Incremental patch done";
                logger.Info(status);

                return patchedConfigs;
            }
            catch (Exception ex)
            {
                logger.Exception("Exception during incremental patching, falling back to full patch", ex);
                status = "Incremental patch failed -> full patch";
                logger.Warning(status);
                runReportLine = BuildRunReport(
                    "Fallback to Full Patch",
                    "Incremental Patch",
                    "Patches Applied: Unknown",
                    "New Patches: Unknown",
                    "Warnings: Unknown",
                    "Errors: Unknown",
                    "Exceptions: 1");
                // On error, fall back to full patch
                return FullPatch();
            }
        }

        private void LoadPhysicsConfig()
        {
            logger.Info("Loading Physics.cfg");
            UrlDir gameDataDir = GameDatabase.Instance.root.AllDirectories.First(d => d.path.EndsWith("GameData") && d.name == "" && d.url == "");
            // need to use a file with a cfg extension to get the right fileType or you can't AddConfig on it
            UrlDir.UrlFile physicsUrlFile = new UrlDir.UrlFile(gameDataDir, new FileInfo(defaultPhysicsPath));
            // Since it loaded the default config badly (sub node only) we clear it first
            physicsUrlFile.configs.Clear();
            // And reload it properly
            ConfigNode physicsContent = ConfigNode.Load(defaultPhysicsPath);
            physicsContent.name = PHYSICS_NODE_NAME;
            physicsUrlFile.AddConfig(physicsContent);
            gameDataDir.files.Add(physicsUrlFile);
        }

        private void SaveModdedPhysics(IEnumerable<IProtoUrlConfig> databaseConfigs)
        {
            IEnumerable<IProtoUrlConfig> configs = databaseConfigs.Where(config => config.NodeType == PHYSICS_NODE_NAME);
            int count = configs.Count();

            if (count == 0)
            {
                logger.Info($"No {PHYSICS_NODE_NAME} node found. No custom Physics config will be saved");
                return;
            }

            if (count > 1)
            {
                logger.Info($"{count} {PHYSICS_NODE_NAME} nodes found. A patch may be wrong. Using the first one");
            }

            configs.First().Node.Save(physicsPath);
        }

        private CacheStatus CheckCache()
        {
            Stopwatch sw = new Stopwatch();
            sw.Start();

            using System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create();
            using System.Security.Cryptography.SHA256 filesha = System.Security.Cryptography.SHA256.Create();
            UrlDir.UrlFile[] files = GameDatabase.Instance.root.AllConfigFiles.ToArray();
            int fileCount = files.Length;
            int fileHashProgressStep = Math.Max(1, fileCount / 20);

            filesSha.Clear();

            for (int i = 0; i < files.Length; i++)
            {
                string url = files[i].GetUrlWithExtension();
                // Hash the file path so the checksum change if files are moved
                byte[] pathBytes = Encoding.UTF8.GetBytes(url);
                sha.TransformBlock(pathBytes, 0, pathBytes.Length, pathBytes, 0);

                // hash the file content
                byte[] contentBytes = File.ReadAllBytes(files[i].fullPath);
                sha.TransformBlock(contentBytes, 0, contentBytes.Length, contentBytes, 0);

                filesha.ComputeHash(contentBytes);
                if (!filesSha.ContainsKey(url))
                {
                    filesSha.Add(url, BitConverter.ToString(filesha.Hash));
                }
                else
                {
                    logger.Warning("Duplicate fileSha key. This should not append. The key is " + url);
                }

                if (i == files.Length - 1 || i % fileHashProgressStep == 0)
                {
                    status = "Checking cache: hashing config files " + (i + 1) + "/" + fileCount;
                }
            }

            // Hash the mods dll path so the checksum change if dlls are moved or removed (impact NEEDS)
            AssemblyLoader.LoadedAssembly[] loadedAssemblies = AssemblyLoader.loadedAssemblies.ToArray();
            int loadedAssemblyCount = loadedAssemblies.Length;
            int assemblyProgressStep = Math.Max(1, loadedAssemblyCount / 10);
            for (int i = 0; i < loadedAssemblyCount; i++)
            {
                AssemblyLoader.LoadedAssembly dll = loadedAssemblies[i];
                string path = dll.url + "/" + dll.name;
                byte[] pathBytes = Encoding.UTF8.GetBytes(path);
                sha.TransformBlock(pathBytes, 0, pathBytes.Length, pathBytes, 0);

                if (i == loadedAssemblyCount - 1 || i % assemblyProgressStep == 0)
                {
                    status = "Checking cache: hashing assemblies " + (i + 1) + "/" + loadedAssemblyCount;
                }
            }

            ModListGenerator.ModAddedByAssembly[] injectedMods = modsAddedByAssemblies.ToArray();
            int injectedModCount = injectedMods.Length;
            int injectedModProgressStep = Math.Max(1, injectedModCount / 10);
            for (int i = 0; i < injectedModCount; i++)
            {
                ModListGenerator.ModAddedByAssembly mod = injectedMods[i];
                byte[] modBytes = Encoding.UTF8.GetBytes(mod.modName);
                sha.TransformBlock(modBytes, 0, modBytes.Length, modBytes, 0);

                if (i == injectedModCount - 1 || i % injectedModProgressStep == 0)
                {
                    status = "Checking cache: hashing injected mods " + (i + 1) + "/" + injectedModCount;
                }
            }

            byte[] godsFinalMessageToHisCreation = Encoding.UTF8.GetBytes("We apologize for the inconvenience.");
            sha.TransformFinalBlock(godsFinalMessageToHisCreation, 0, godsFinalMessageToHisCreation.Length);

            configSha = BitConverter.ToString(sha.Hash);
            sha.Clear();
            filesha.Clear();

            sw.Stop();

            logger.Info("SHA generated in " + ((float)sw.ElapsedMilliseconds / 1000).ToString("F3") + "s");
            logger.Info("      SHA = " + configSha);

            CacheStatus cacheStatus = new CacheStatus();
            cacheStatus.Summary = "metadata not found";
            cacheStatus.NextAction = "full patch";
            
            if (File.Exists(shaPath))
            {
                ConfigNode shaConfigNode = ConfigNode.Load(shaPath);
                if (shaConfigNode != null && shaConfigNode.HasValue("SHA") && shaConfigNode.HasValue("version") && shaConfigNode.HasValue("KSPVersion"))
                {
                    string storedSHA = shaConfigNode.GetValue("SHA");
                    string version = shaConfigNode.GetValue("version");
                    string kspVersion = shaConfigNode.GetValue("KSPVersion");
                    ConfigNode filesShaNode = shaConfigNode.GetNode("FilesSHA");

                    if (filesShaNode == null)
                    {
                        cacheStatus.IsValid = false;
                        cacheStatus.Summary = "metadata missing FilesSHA";
                        cacheStatus.NextAction = "full patch";
                        logger.Info("Cache rejected: FilesSHA node missing");
                        return cacheStatus;
                    }
                    
                    CheckFilesChangeStatus filesStatus = CheckFilesChange(files, filesShaNode);
                    
                    cacheStatus.AddedFiles = filesStatus.AddedFiles;
                    cacheStatus.ModifiedFiles = filesStatus.ModifiedFiles;
                    cacheStatus.DeletedFiles = filesStatus.DeletedFiles;

                    bool versionCompatible = version.Equals(Assembly.GetExecutingAssembly().GetName().Version.ToString());
                    bool kspCompatible = kspVersion.Equals(Versioning.version_major + "." + Versioning.version_minor + "." + Versioning.Revision + "." + Versioning.BuildID);
                    bool cacheFilesPresent = File.Exists(cachePath) && File.Exists(physicsPath) && File.Exists(techTreePath);
                    bool shaMatches = storedSHA.Equals(configSha);

                    // If files changed we can still use cache as a baseline for incremental patching.
                    cacheStatus.IsValid = versionCompatible && kspCompatible && cacheFilesPresent && (cacheStatus.HasChanges || shaMatches);
                    
                    logger.Info("Cache SHA = " + storedSHA);
                    logger.Info("Cache valid = " + cacheStatus.IsValid);
                    logger.Info("Incremental patching available = " + cacheStatus.CanUseIncrementalPatching);

                    if (!versionCompatible)
                        logger.Info("Cache rejected: ModuleManager version mismatch");

                    if (!kspCompatible)
                        logger.Info("Cache rejected: KSP version mismatch");

                    if (!cacheFilesPresent)
                    {
                        List<string> missingFiles = new List<string>();
                        if (!File.Exists(cachePath)) missingFiles.Add(cachePath);
                        if (!File.Exists(physicsPath)) missingFiles.Add(physicsPath);
                        if (!File.Exists(techTreePath)) missingFiles.Add(techTreePath);
                        logger.Info("Cache rejected: required cache files missing: " + string.Join(", ", missingFiles));
                    }

                    if (!cacheStatus.HasChanges && !shaMatches)
                        logger.Info("Cache rejected: checksum changed without a file-level change set");

                    if (cacheStatus.HasChanges)
                    {
                        logger.Info($"Detected file changes: Added={cacheStatus.AddedFiles.Count}, Modified={cacheStatus.ModifiedFiles.Count}, Deleted={cacheStatus.DeletedFiles.Count}");
                    }

                    if (!cacheStatus.IsValid)
                    {
                        cacheStatus.Summary = "failed compatibility/integrity checks";
                        cacheStatus.NextAction = "full patch";
                    }
                    else if (cacheStatus.CanUseIncrementalPatching)
                    {
                        cacheStatus.Summary = $"valid; changes Added={cacheStatus.AddedFiles.Count}, Modified={cacheStatus.ModifiedFiles.Count}, Deleted={cacheStatus.DeletedFiles.Count}";
                        cacheStatus.NextAction = "incremental patch";
                    }
                    else
                    {
                        cacheStatus.Summary = "valid; no config file changes";
                        cacheStatus.NextAction = "load cache";
                    }
                }
                else
                {
                    cacheStatus.IsValid = false;
                    cacheStatus.Summary = "metadata malformed/incomplete";
                    cacheStatus.NextAction = "full patch";
                    logger.Info("Cache rejected: SHA metadata file is malformed or missing required values");
                }
            }
            
            return cacheStatus;
        }

        private class CheckFilesChangeStatus
        {
            public List<string> AddedFiles { get; set; } = new List<string>();
            public List<string> ModifiedFiles { get; set; } = new List<string>();
            public List<string> DeletedFiles { get; set; } = new List<string>();
        }

        private CheckFilesChangeStatus CheckFilesChange(UrlDir.UrlFile[] files, ConfigNode shaConfigNode)
        {
            CheckFilesChangeStatus result = new CheckFilesChangeStatus();
            StringBuilder changes = new StringBuilder();
            int fileCount = files.Length;
            int progressStep = Math.Max(1, fileCount / 20);

            changes.Append("Detected file changes:\n");

            // Check for modified files
            for (int i = 0; i < files.Length; i++)
            {
                string url = files[i].GetUrlWithExtension();
                ConfigNode fileNode = GetFileNode(shaConfigNode, url);
                string fileSha = fileNode?.GetValue("SHA");

                if (fileNode == null)
                    continue;

                if (fileSha == null || filesSha[url] != fileSha)
                {
                    changes.Append("Modified: " + fileNode.GetValue("filename") + "\n");
                    result.ModifiedFiles.Add(url);
                }

                if (i == files.Length - 1 || i % progressStep == 0)
                {
                    status = "Checking cache: scanning modified files " + (i + 1) + "/" + fileCount;
                }
            }
            
            // Check for added and remove tracked files
            for (int i = 0; i < files.Length; i++)
            {
                string url = files[i].GetUrlWithExtension();
                ConfigNode fileNode = GetFileNode(shaConfigNode, url);

                if (fileNode == null)
                {
                    changes.Append("Added   : " + url + "\n");
                    result.AddedFiles.Add(url);
                }
                else
                {
                    shaConfigNode.RemoveNode(fileNode);
                }

                if (i == files.Length - 1 || i % progressStep == 0)
                {
                    status = "Checking cache: scanning added files " + (i + 1) + "/" + fileCount;
                }
            }
            
            // Remaining nodes are deleted files
            foreach (ConfigNode fileNode in shaConfigNode.GetNodes())
            {
                string deletedUrl = fileNode.GetValue("filename");
                changes.Append("Deleted : " + deletedUrl + "\n");
                result.DeletedFiles.Add(deletedUrl);
            }

            status = "Checking cache: finalizing change set";
            
            if (result.AddedFiles.Count > 0 || result.ModifiedFiles.Count > 0 || result.DeletedFiles.Count > 0)
                logger.Info(changes.ToString());
            
            return result;
        }

        private ConfigNode GetFileNode(ConfigNode shaConfigNode, string filename)
        {
            for (int i = 0; i < shaConfigNode.nodes.Count; i++)
            {
                ConfigNode file = shaConfigNode.nodes[i];
                if (file.name == "FILE" && file.GetValue("filename") == filename)
                    return file;
            }
            return null;
        }

        private void SnapshotPreUpdateCacheFiles()
        {
            try
            {
                if (File.Exists(cachePath))
                {
                    File.Copy(cachePath, preUpdateCachePath, true);
                    logger.Info("Saved pre-update cache snapshot to " + preUpdateCachePath);
                }

                if (File.Exists(shaPath))
                {
                    File.Copy(shaPath, preUpdateShaPath, true);
                    logger.Info("Saved pre-update SHA snapshot to " + preUpdateShaPath);
                }
            }
            catch (Exception e)
            {
                logger.Exception("Exception while creating pre-update cache snapshot", e);
            }
        }


        private void CreateCache(IEnumerable<IProtoUrlConfig> databaseConfigs, int patchedNodeCount, int fullPatchedNodeCount = -1)
        {
            ConfigNode shaConfigNode = new ConfigNode();
            shaConfigNode.AddValue("SHA", configSha);
            shaConfigNode.AddValue("version", Assembly.GetExecutingAssembly().GetName().Version.ToString());
            shaConfigNode.AddValue("KSPVersion", Versioning.version_major + "." + Versioning.version_minor + "." + Versioning.Revision + "." + Versioning.BuildID);
            ConfigNode filesSHANode = shaConfigNode.AddNode("FilesSHA");

            ConfigNode cache = new ConfigNode();

            cache.AddValue("patchedNodeCount", patchedNodeCount.ToString());
            if (fullPatchedNodeCount >= 0)
                cache.AddValue("fullPatchedNodeCount", fullPatchedNodeCount.ToString());

            IProtoUrlConfig[] configs = databaseConfigs as IProtoUrlConfig[] ?? databaseConfigs.ToArray();
            int totalConfigCount = configs.Length;
            int progressUpdateStep = Math.Max(1, totalConfigCount / 20);

            for (int i = 0; i < totalConfigCount; i++)
            {
                IProtoUrlConfig urlConfig = configs[i];
                ConfigNode node = cache.AddNode("UrlConfig");
                node.AddValue("parentUrl", urlConfig.UrlFile.GetUrlWithExtension());

                ConfigNode urlNode = urlConfig.Node.DeepCopy();
                urlNode.EscapeValuesRecursive();

                node.AddNode(urlNode);

                if (i == totalConfigCount - 1 || i % progressUpdateStep == 0)
                {
                    status = "ModuleManager: writing cache entries " + (i + 1) + "/" + totalConfigCount;
                }
            }

            foreach (var file in GameDatabase.Instance.root.AllConfigFiles)
            {
                string url = file.GetUrlWithExtension();
                // "/Physics" is the node we created manually to loads the PHYSIC config
                if (file.url != "/Physics" && filesSha.ContainsKey(url))
                {
                    ConfigNode shaNode = filesSHANode.AddNode("FILE");
                    shaNode.AddValue("filename", url);
                    shaNode.AddValue("SHA", filesSha[url]);
                    filesSha.Remove(url);
                }
            }

            status = "ModuleManager: saving cache files";
            logger.Info("Saving cache");
            SnapshotPreUpdateCacheFiles();

            try
            {
                shaConfigNode.Save(shaPath);
            }
            catch (Exception e)
            {
                logger.Exception("Exception while saving the SHA", e);
            }
            try
            {
                cache.Save(cachePath);
                return;
            }
            catch (NullReferenceException e)
            {
                logger.Exception("NullReferenceException while saving the cache", e);
            }
            catch (Exception e)
            {
                logger.Exception("Exception while saving the cache", e);
            }

            try
            {
                logger.Error("An error occurred while creating the cache. Deleting cache files to avoid keeping a bad cache");
                if (File.Exists(cachePath))
                    File.Delete(cachePath);
                if (File.Exists(shaPath))
                    File.Delete(shaPath);
            }
            catch (Exception e)
            {
                logger.Exception("Exception while deleting the cache", e);
            }
        }

        private void SaveModdedTechTree(IEnumerable<IProtoUrlConfig> databaseConfigs)
        {
            IEnumerable<IProtoUrlConfig> configs = databaseConfigs.Where(config => config.NodeType == TECH_TREE_NODE_NAME);
            int count = configs.Count();

            if (count == 0)
            {
                logger.Info($"No {TECH_TREE_NODE_NAME} node found. No custom {TECH_TREE_NODE_NAME} will be saved");
                return;
            }

            if (count > 1)
            {
                logger.Info($"{count} {TECH_TREE_NODE_NAME} nodes found. A patch may be wrong. Using the first one");
            }

            ConfigNode techNode = new ConfigNode(TECH_TREE_NODE_NAME);
            techNode.AddNode(configs.First().Node);
            techNode.Save(techTreePath);
        }

        private IEnumerable<IProtoUrlConfig> LoadCache()
        {
            ConfigNode cache = ConfigNode.Load(cachePath);
            int cachedPatchedNodeCount = -1;
            if (cache.HasValue("patchedNodeCount"))
                int.TryParse(cache.GetValue("patchedNodeCount"), out cachedPatchedNodeCount);

            // fullPatchedNodeCount is written only by FullPatch and preserved by IncrementalPatch.
            // Prefer it over patchedNodeCount, which IncrementalPatch may have set to a small incremental value.
            int fullPatchedNodeCount = -1;
            if (cache.HasValue("fullPatchedNodeCount"))
                int.TryParse(cache.GetValue("fullPatchedNodeCount"), out fullPatchedNodeCount);

            lastCachedPatchedNodeCount = fullPatchedNodeCount >= 0 ? fullPatchedNodeCount : cachedPatchedNodeCount;

            // Create the fake file where we load the physic config cache
            UrlDir gameDataDir = GameDatabase.Instance.root.AllDirectories.First(d => d.path.EndsWith("GameData") && d.name == "" && d.url == "");
            // need to use a file with a cfg extension to get the right fileType or you can't AddConfig on it
            UrlDir.UrlFile physicsUrlFile = new UrlDir.UrlFile(gameDataDir, new FileInfo(defaultPhysicsPath));
            gameDataDir.files.Add(physicsUrlFile);

            List<IProtoUrlConfig> databaseConfigs = new List<IProtoUrlConfig>(cache.nodes.Count);
            int cacheNodeCount = cache.nodes.Count;
            int cacheLoadProgressStep = Math.Max(1, cacheNodeCount / 20);

            for (int i = 0; i < cache.nodes.Count; i++)
            {
                ConfigNode node = cache.nodes[i];
                string parentUrl = node.GetValue("parentUrl");

                UrlDir.UrlFile parent = gameDataDir.Find(parentUrl);
                if (parent != null)
                {
                    node.nodes[0].UnescapeValuesRecursive();
                    databaseConfigs.Add(new ProtoUrlConfig(parent, node.nodes[0]));
                }
                else
                {
                    logger.Warning("Skipping cache entry with missing parent: " + parentUrl);
                }

                if (i == cache.nodes.Count - 1 || i % cacheLoadProgressStep == 0)
                {
                    status = "Loading from cache: rebuilding config database " + (i + 1) + "/" + cacheNodeCount;
                }
            }

            status = "ModuleManager: loaded " + databaseConfigs.Count + " cached config entr" + (databaseConfigs.Count == 1 ? "y" : "ies");
            if (cachedPatchedNodeCount >= 0)
                logger.Info("Cache metadata: last patch pass applied " + cachedPatchedNodeCount + " patch" + (cachedPatchedNodeCount != 1 ? "es" : ""));

            runReportLine = BuildRunReport(
                "Success",
                "Cache Load",
                "Configs: " + databaseConfigs.Count,
                "Patches Applied: " + (lastCachedPatchedNodeCount >= 0 ? lastCachedPatchedNodeCount.ToString() : "Unknown"));

            logger.Info("Cache loaded");

            return databaseConfigs;
        }

        private void StatusUpdate(IPatchProgress progress, string activity = null)
        {
            status = "ModuleManager: " + progress.Counter.patchedNodes + " patch" + (progress.Counter.patchedNodes != 1 ? "es" : "") + " applied";
            if (progress.ProgressFraction < 1f - float.Epsilon)
                status += " (" + progress.ProgressFraction.ToString("P0") + ")";

            if (activity != null)
                status += "\n" + activity;

            if (progress.Counter.warnings > 0)
                status += ", found <color=yellow>" + progress.Counter.warnings + " warning" + (progress.Counter.warnings != 1 ? "s" : "") + "</color>";

            if (progress.Counter.errors > 0)
                status += ", found <color=orange>" + progress.Counter.errors + " error" + (progress.Counter.errors != 1 ? "s" : "") + "</color>";

            if (progress.Counter.exceptions > 0)
                status += ", encountered <color=red>" + progress.Counter.exceptions + " exception" + (progress.Counter.exceptions != 1 ? "s" : "") + "</color>";
        }

        #region Applying Patches

        // Name is group 1, index is group 2, vector related filed is group 3, vector separator is group 4, operator is group 5
        private static readonly Regex parseValue = new Regex(@"([\w\&\-\.\?\*\#+/^!\(\) ]+(?:,[^*\d][\w\&\-\.\?\*\(\) ]*)*)(?:,(-?[0-9\*]+))?(?:\[((?:[0-9\*]+)+)(?:,(.))?\])?");

        // ModifyNode applies the ConfigNode mod as a 'patch' to ConfigNode original, then returns the patched ConfigNode.
        // it uses FindConfigNodeIn(src, nodeType, nodeName, nodeTag) to recurse.
        public static ConfigNode ModifyNode(NodeStack original, ConfigNode mod, PatchContext context)
        {
            ConfigNode newNode = original.value.DeepCopy();
            NodeStack nodeStack = original.ReplaceValue(newNode);

            #region Values

            #if LOGSPAM
            string vals = "[ModuleManager] modding values";
            #endif
            foreach (ConfigNode.Value modVal in mod.values)
            {
                #if LOGSPAM
                vals += "\n   " + modVal.name + "= " + modVal.value;
                #endif

                Command cmd = CommandParser.Parse(modVal.name, out string valName);

                Operator op;
                if (valName.Length > 2 && valName[valName.Length - 2] == ',')
                    op = Operator.Assign;
                else
                    op = OperatorParser.Parse(valName, out valName);

                if (cmd == Command.Special)
                {
                    ConfigNode.Value val = RecurseVariableSearch(valName, nodeStack.Push(mod), context);

                    if (val == null)
                    {
                        context.progress.Error(context.patchUrl, "Error - Cannot find value assigning command: " + valName);
                        continue;
                    }

                    if (op != Operator.Assign)
                    {
                        if (double.TryParse(modVal.value, NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out double s)
                            && double.TryParse(val.value, NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out double os))
                        {
                            switch (op)
                            {
                                case Operator.Multiply:
                                    val.value = (os * s).ToString(CultureInfo.InvariantCulture);
                                    break;

                                case Operator.Divide:
                                    val.value = (os / s).ToString(CultureInfo.InvariantCulture);
                                    break;

                                case Operator.Add:
                                    val.value = (os + s).ToString(CultureInfo.InvariantCulture);
                                    break;

                                case Operator.Subtract:
                                    val.value = (os - s).ToString(CultureInfo.InvariantCulture);
                                    break;

                                case Operator.Exponentiate:
                                    val.value = Math.Pow(os, s).ToString(CultureInfo.InvariantCulture);
                                    break;
                            }
                        }
                    }
                    else
                    {
                        val.value = modVal.value;
                    }
                    continue;
                }

                Match match = parseValue.Match(valName);
                if (!match.Success)
                {
                    context.progress.Error(context.patchUrl, "Error - Cannot parse value modifying command: " + valName);
                    continue;
                }

                // Get the bits and pieces from the regexp
                valName = match.Groups[1].Value;

                // Get a position for editing a vector
                int position = 0;
                bool isPosStar = false;
                if (match.Groups[3].Success)
                {
                    if (match.Groups[3].Value == "*")
                        isPosStar = true;
                    else if (!int.TryParse(match.Groups[3].Value, out position))
                    {
                        context.progress.Error(context.patchUrl, "Error - Unable to parse number as number. Very odd.");
                        continue;
                    }
                }
                char seperator = ',';
                if (match.Groups[4].Success)
                {
                    seperator = match.Groups[4].Value[0];
                }

                // In this case insert the value at position index (with the same node names)
                int index = 0;
                bool isStar = false;
                if (match.Groups[2].Success)
                {
                    if (match.Groups[2].Value == "*")
                        isStar = true;
                    // can have "node,n *" (for *= ect)
                    else if (!int.TryParse(match.Groups[2].Value, out index))
                    {
                        context.progress.Error(context.patchUrl, "Error - Unable to parse number as number. Very odd.");
                        continue;
                    }
                }

                int valCount = 0;
                for (int i=0; i<newNode.CountValues; i++)
                    if (newNode.values[i].name == valName)
                        valCount++;

                string varValue;
                switch (cmd)
                {
                    case Command.Insert:
                        if (match.Groups[5].Success)
                        {
                            context.progress.Error(context.patchUrl, "Error - Cannot use operators with insert value: " + mod.name);
                        }
                        else
                        {
                            // Insert at the end by default
                            varValue = ProcessVariableSearch(modVal.value, nodeStack, context);
                            if (varValue != null)
                                InsertValue(newNode, match.Groups[2].Success ? index : int.MaxValue, valName, varValue);
                            else
                                context.progress.Error(context.patchUrl, "Error - Cannot parse variable search when inserting new key " + valName + " = " +
                                    modVal.value);
                        }
                        break;

                    case Command.Replace:
                        if (match.Groups[2].Success || match.Groups[5].Success || valName.Contains('*')
                            || valName.Contains('?'))
                        {
                            if (match.Groups[2].Success)
                                context.progress.Error(context.patchUrl, "Error - Cannot use index with replace (%) value: " + mod.name);
                            if (match.Groups[5].Success)
                                context.progress.Error(context.patchUrl, "Error - Cannot use operators with replace (%) value: " + mod.name);
                            if (valName.Contains('*') || valName.Contains('?'))
                                context.progress.Error(context.patchUrl, "Error - Cannot use wildcards (* or ?) with replace (%) value: " + mod.name);
                        }
                        else
                        {
                            varValue = ProcessVariableSearch(modVal.value, nodeStack, context);
                            if (varValue != null)
                            {
                                newNode.RemoveValues(valName);
                                newNode.AddValueSafe(valName, varValue);
                            }
                            else
                            {
                                context.progress.Error(context.patchUrl, "Error - Cannot parse variable search when replacing (%) key " + valName + " = " +
                                    modVal.value);
                            }
                        }
                        break;

                    case Command.Edit:
                    case Command.Copy:

                        // Format is @key = value or @key *= value or @key += value or @key -= value
                        // or @key,index = value or @key,index *= value or @key,index += value or @key,index -= value

                        while (index < valCount)
                        {
                            varValue = ProcessVariableSearch(modVal.value, nodeStack, context);

                            if (varValue != null)
                            {
                                string value = FindAndReplaceValue(
                                    mod,
                                    ref valName,
                                    varValue, newNode,
                                    op,
                                    index,
                                    out ConfigNode.Value origVal,
                                    context,
                                    match.Groups[3].Success,
                                    position,
                                    isPosStar,
                                    seperator
                                );

                                if (value != null)
                                {
                                    #if LOGSPAM
                                    if (origVal.value != value)
                                        vals += ": " + origVal.value + " -> " + value;
                                    #endif

                                    if (cmd != Command.Copy)
                                        origVal.value = value;
                                    else
                                        newNode.AddValueSafe(valName, value);
                                }
                            }
                            else
                            {
                                context.progress.Error(context.patchUrl, "Error - Cannot parse variable search when editing key " + valName + " = " + modVal.value);
                            }

                            if (isStar) index++;
                            else break;
                        }
                        break;

                    case Command.Delete:
                        if (match.Groups[5].Success)
                        {
                            context.progress.Error(context.patchUrl, "Error - Cannot use operators with delete (- or !) value: " + mod.name);
                        }
                        else if (match.Groups[2].Success)
                        {
                            while (index < valCount)
                            {
                                // If there is an index, use it.
                                ConfigNode.Value v = FindValueIn(newNode, valName, index);
                                if (v != null)
                                    newNode.values.Remove(v);
                                if (isStar) index++;
                                else break;
                            }
                        }
                        else if (valName.Contains('*') || valName.Contains('?'))
                        {
                            // Delete all matching wildcard
                            ConfigNode.Value last = null;
                            while (true)
                            {
                                ConfigNode.Value v = FindValueIn(newNode, valName, index++);
                                if (v == last)
                                    break;
                                last = v;
                                newNode.values.Remove(v);
                            }
                        }
                        else
                        {
                            // Default is to delete ALL values that match. (backwards compatibility)
                            newNode.RemoveValues(valName);
                        }
                        break;

                    case Command.Rename:
                        if (nodeStack.IsRoot)
                        {
                            context.progress.Error(context.patchUrl, "Error - Renaming nodes does not work on top nodes");
                            break;
                        }
                        newNode.name = modVal.value;
                        break;

                    case Command.Create:
                        if (match.Groups[2].Success || match.Groups[5].Success || valName.Contains('*')
                            || valName.Contains('?'))
                        {
                            if (match.Groups[2].Success)
                                context.progress.Error(context.patchUrl, "Error - Cannot use index with create (&) value: " + mod.name);
                            if (match.Groups[5].Success)
                                context.progress.Error(context.patchUrl, "Error - Cannot use operators with create (&) value: " + mod.name);
                            if (valName.Contains('*') || valName.Contains('?'))
                                context.progress.Error(context.patchUrl, "Error - Cannot use wildcards (* or ?) with create (&) value: " + mod.name);
                        }
                        else
                        {
                            varValue = ProcessVariableSearch(modVal.value, nodeStack, context);
                            if (varValue != null)
                            {
                                if (!newNode.HasValue(valName))
                                    newNode.AddValueSafe(valName, varValue);
                            }
                            else
                            {
                                context.progress.Error(context.patchUrl, "Error - Cannot parse variable search when replacing (&) key " + valName + " = " +
                                    modVal.value);
                            }
                        }
                        break;
                }
            }
            #if LOGSPAM
            log(vals);
            #endif

            #endregion Values

            #region Nodes

            foreach (ConfigNode subMod in mod.nodes)
            {
                subMod.name = subMod.name.RemoveWS();

                if (!subMod.name.IsBracketBalanced())
                {
                    context.progress.Error(context.patchUrl,
                        "Error - Skipping a patch subnode with unbalanced square brackets or a space (replace them with a '?') in "
                        + mod.name + " : \n" + subMod.name + "\n");
                    continue;
                }

                string subName = subMod.name;
                Command command = CommandParser.Parse(subName, out string tmp);

                if (command == Command.Insert)
                {
                    ConfigNode newSubMod = new ConfigNode(subMod.name);
                    newSubMod = ModifyNode(nodeStack.Push(newSubMod), subMod, context);
                    subName = newSubMod.name;
                    if (subName.Contains(",") && int.TryParse(subName.Split(',')[1], out int index))
                    {
                        // In this case insert the node at position index (with the same node names)
                        newSubMod.name = subName.Split(',')[0];
                        InsertNode(newNode, newSubMod, index);
                    }
                    else
                    {
                        newNode.AddNode(newSubMod);
                    }
                }
                else if (command == Command.Paste)
                {
                    //int start = subName.IndexOf('[');
                    //int end = subName.LastIndexOf(']');
                    //if (start == -1 || end == -1 || end - start < 1)
                    //{
                    //    log("Pasting a node require a [path] to the node to paste" + mod.name + " : \n" + subMod.name + "\n");
                    //    errorCount++;
                    //    continue;
                    //}

                    //string newName = subName.Substring(0, start);
                    //string path = subName.Substring(start + 1, end - start - 1);

                    ConfigNode toPaste = RecurseNodeSearch(subName.Substring(1), nodeStack, context);

                    if (toPaste == null)
                    {
                        context.progress.Error(context.patchUrl, "Error - Can not find the node to paste in " + mod.name + " : " + subMod.name + "\n");
                        continue;
                    }

                    ConfigNode newSubMod = new ConfigNode(toPaste.name);
                    newSubMod = ModifyNode(nodeStack.Push(newSubMod), toPaste, context);
                    if (subName.LastIndexOf(',') > 0 && int.TryParse(subName.Substring(subName.LastIndexOf(',') + 1), out int index))
                    {
                        // In this case insert the node at position index
                        InsertNode(newNode, newSubMod, index);
                    }
                    else
                        newNode.AddNode(newSubMod);
                }
                else
                {
                    string constraints = "";
                    string tag = "";
                    string nodeType, nodeName;
                    int index = 0;
                    #if LOGSPAM
                    string msg = "";
                    #endif
                    List<ConfigNode> subNodes = new List<ConfigNode>();

                    // three ways to specify:
                    // NODE,n will match the nth node (NODE is the same as NODE,0)
                    // NODE,* will match ALL nodes
                    // NODE:HAS[condition] will match ALL nodes with condition
                    if (subName.Contains(":HAS[", out int hasStart))
                    {
                        constraints = subName.Substring(hasStart + 5, subName.LastIndexOf(']') - hasStart - 5);
                        subName = subName.Substring(0, hasStart);
                    }

                    if (subName.Contains(","))
                    {
                        tag = subName.Split(',')[1];
                        subName = subName.Split(',')[0];
                        int.TryParse(tag, out index);
                    }

                    if (subName.Contains("["))
                    {
                        // format @NODETYPE[Name] {...}
                        // or @NODETYPE[Name, index] {...}
                        nodeType = subName.Substring(1).Split('[')[0];
                        nodeName = subName.Split('[')[1].Replace("]", "");
                    }
                    else
                    {
                        // format @NODETYPE {...} or ! instead of @
                        nodeType = subName.Substring(1);
                        nodeName = null;
                    }

                    if (tag == "*" || constraints.Length > 0)
                    {
                        // get ALL nodes
                        if (command != Command.Replace)
                        {
                            ConfigNode n, last = null;
                            while (true)
                            {
                                n = FindConfigNodeIn(newNode, nodeType, nodeName, index++);
                                if (n == last || n == null)
                                    break;
                                if (CheckConstraints(n, constraints))
                                    subNodes.Add(n);
                                last = n;
                            }
                        }
#if LOGSPAM
                        else
                            msg += "  cannot wildcard a % node: " + subMod.name + "\n";
#endif
                    }
                    else
                    {
                        // just get one node
                        ConfigNode n = FindConfigNodeIn(newNode, nodeType, nodeName, index);
                        if (n != null)
                            subNodes.Add(n);
                    }

                    if (command == Command.Replace)
                    {
                        // if the original exists modify it
                        if (subNodes.Count > 0)
                        {
                            #if LOGSPAM
                            msg += "  Applying subnode " + subMod.name + "\n";
                            #endif
                            ConfigNode newSubNode = ModifyNode(nodeStack.Push(subNodes[0]), subMod, context);
                            subNodes[0].ShallowCopyFrom(newSubNode);
                            subNodes[0].name = newSubNode.name;
                        }
                        else
                        {
                            // if not add the mod node without the % in its name
                            #if LOGSPAM
                            msg += "  Adding subnode " + subMod.name + "\n";
                            #endif

                            ConfigNode copy = new ConfigNode(nodeType);

                            if (nodeName != null)
                                copy.AddValueSafe("name", nodeName);

                            ConfigNode newSubNode = ModifyNode(nodeStack.Push(copy), subMod, context);
                            newNode.nodes.Add(newSubNode);
                        }
                    }
                    else if (command == Command.Create)
                    {
                        if (subNodes.Count == 0)
                        {
                            #if LOGSPAM
                            msg += "  Adding subnode " + subMod.name + "\n";
                            #endif

                            ConfigNode copy = new ConfigNode(nodeType);

                            if (nodeName != null)
                                copy.AddValueSafe("name", nodeName);

                            ConfigNode newSubNode = ModifyNode(nodeStack.Push(copy), subMod, context);
                            newNode.nodes.Add(newSubNode);
                        }
                    }
                    else
                    {
                        // find each original subnode to modify, modify it and add the modified.
                        #if LOGSPAM
                        if (subNodes.Count == 0) // no nodes to modify!
                            msg += "  Could not find node(s) to modify: " + subMod.name + "\n";
                        #endif

                        foreach (ConfigNode subNode in subNodes)
                        {
                            #if LOGSPAM
                            msg += "  Applying subnode " + subMod.name + "\n";
                            #endif
                            ConfigNode newSubNode;
                            switch (command)
                            {
                                case Command.Edit:

                                    // Edit in place
                                    newSubNode = ModifyNode(nodeStack.Push(subNode), subMod, context);
                                    subNode.ShallowCopyFrom(newSubNode);
                                    subNode.name = newSubNode.name;
                                    break;

                                case Command.Delete:

                                    // Delete the node
                                    newNode.nodes.Remove(subNode);
                                    break;

                                case Command.Copy:

                                    // Copy the node
                                    newSubNode = ModifyNode(nodeStack.Push(subNode), subMod, context);
                                    newNode.nodes.Add(newSubNode);
                                    break;
                            }
                        }
                    }
                    #if LOGSPAM
                    print(msg);
                    #endif
                }
            }

            #endregion Nodes

            return newNode;
        }


        // Search for a ConfigNode by a path alike string
        private static ConfigNode RecurseNodeSearch(string path, NodeStack nodeStack, PatchContext context)
        {
            //log("Path : \"" + path + "\"");

            if (path[0] == '/')
            {
                return RecurseNodeSearch(path.Substring(1), nodeStack.Root, context);
            }

            int nextSep = path.IndexOf('/');

            bool root = (path[0] == '@');
            int shift = root ? 1 : 0;
            string subName = (nextSep != -1) ? path.Substring(shift, nextSep - shift) : path.Substring(shift);
            string nodeType, nodeName;
            string constraint = "";

            int index = 0;
            if (subName.Contains(":HAS[", out int hasStart))
            {
                constraint = subName.Substring(hasStart + 5, subName.LastIndexOf(']') - hasStart - 5);
                subName = subName.Substring(0, hasStart);
            }
            else if (subName.Contains(","))
            {
                string tag = subName.Split(',')[1];
                subName = subName.Split(',')[0];
                int.TryParse(tag, out index);
            }

            if (subName.Contains("["))
            {
                // NODETYPE[Name]
                nodeType = subName.Split('[')[0];
                nodeName = subName.Split('[')[1].Replace("]", "");
            }
            else
            {
                // NODETYPE
                nodeType = subName;
                nodeName = null;
            }

            // ../XXXXX
            if (path.StartsWith("../"))
            {
                if (nodeStack.IsRoot)
                    return null;

                return RecurseNodeSearch(path.Substring(3), nodeStack.Pop(), context);
            }

            //log("nextSep : \"" + nextSep + " \" root : \"" + root + " \" nodeType : \"" + nodeType + "\" nodeName : \"" + nodeName + "\"");

            // @XXXXX
            if (root)
            {
                bool foundNodeType = false;
                foreach (IProtoUrlConfig urlConfig in context.databaseConfigs)
                {
                    ConfigNode node = urlConfig.Node;

                    if (node.name != nodeType) continue;

                    foundNodeType = true;

                    if (nodeName == null || (node.GetValue("name") is string testNodeName && WildcardMatch(testNodeName, nodeName)))
                    {
                        nodeStack = new NodeStack(node);
                        break;
                    }
                }

                if (!foundNodeType) context.logger.Warning("Can't find nodeType:" + nodeType);
                if (nodeStack == null) return null;
            }
            else
            {
                if (constraint.Length > 0)
                {
                    // get the first one matching
                    ConfigNode last = null;
                    while (true)
                    {
                        ConfigNode n = FindConfigNodeIn(nodeStack.value, nodeType, nodeName, index++);
                        if (n == last || n == null)
                        {
                            nodeStack = null;
                            break;
                        }
                        if (CheckConstraints(n, constraint))
                        {
                            nodeStack = nodeStack.Push(n);
                            break;
                        }
                        last = n;
                    }
                }
                else
                {
                    // just get one node
                    nodeStack = nodeStack.Push(FindConfigNodeIn(nodeStack.value, nodeType, nodeName, index));
                }
            }

            // XXXXXX/
            if (nextSep > 0 && nodeStack != null)
            {
                path = path.Substring(nextSep + 1);
                //log("NewPath : \"" + path + "\"");
                return RecurseNodeSearch(path, nodeStack, context);
            }

            return nodeStack.value;
        }

        // KeyName is group 1, index is group 2, value index is group 3, value separator is group 4
        private static readonly Regex parseVarKey = new Regex(@"([\w\&\-\.]+)(?:,((?:[0-9]+)+))?(?:\[((?:[0-9]+)+)(?:,(.))?\])?");

        // Search for a value by a path alike string
        private static ConfigNode.Value RecurseVariableSearch(string path, NodeStack nodeStack, PatchContext context)
        {
            //log("path:" + path);
            if (path[0] == '/')
                return RecurseVariableSearch(path.Substring(1), nodeStack.Root, context);
            int nextSep = path.IndexOf('/');

            // make sure we don't stop on a ",/" which would be a value separator
            // it's a hack that should be replaced with a proper regex for the whole node search
            while (nextSep > 0 && path[nextSep - 1] == ',')
                nextSep = path.IndexOf('/', nextSep + 1);

            if (path[0] == '@')
            {
                if (nextSep < 2)
                    return null;

                string subName = path.Substring(1, nextSep - 1);
                string nodeType, nodeName;

                if (subName.Contains("["))
                {
                    // @NODETYPE[Name]/
                    nodeType = subName.Split('[')[0];
                    nodeName = subName.Split('[')[1].Replace("]", "");
                }
                else
                {
                    // @NODETYPE/
                    nodeType = subName;
                    nodeName = null;
                }

                bool foundNodeType = false;
                foreach (IProtoUrlConfig urlConfig in context.databaseConfigs)
                {
                    ConfigNode node = urlConfig.Node;

                    if (node.name != nodeType) continue;

                    foundNodeType = true;

                    if (nodeName == null || (node.GetValue("name") is string testNodeName && WildcardMatch(testNodeName, nodeName)))
                    {
                        return RecurseVariableSearch(path.Substring(nextSep + 1), new NodeStack(node), context);
                    }
                }

                if (!foundNodeType) context.logger.Warning("Can't find nodeType:" + nodeType);

                return null;
            }
            if (path.StartsWith("../"))
            {
                if (nodeStack.IsRoot)
                    return null;

                return RecurseVariableSearch(path.Substring(3), nodeStack.Pop(), context);
            }

            // Node search
            if (nextSep > 0 && path[nextSep - 1] != ',')
            {
                // Big case of code duplication here ...
                // TODO : replace with a regex

                string subName = path.Substring(0, nextSep);
                string constraint = "";
                string nodeType, nodeName;
                int index = 0;
                if (subName.Contains(":HAS[", out int hasStart))
                {
                    constraint = subName.Substring(hasStart + 5, subName.LastIndexOf(']') - hasStart - 5);
                    subName = subName.Substring(0, hasStart);
                }
                else if (subName.Contains(','))
                {
                    string tag = subName.Split(',')[1];
                    subName = subName.Split(',')[0];
                    int.TryParse(tag, out index);
                }

                if (subName.Contains("["))
                {
                    // format NODETYPE[Name] {...}
                    // or NODETYPE[Name, index] {...}
                    nodeType = subName.Split('[')[0];
                    nodeName = subName.Split('[')[1].Replace("]", "");
                }
                else
                {
                    // format NODETYPE {...}
                    nodeType = subName;
                    nodeName = null;
                }

                if (constraint.Length > 0)
                {
                    // get the first one matching
                    ConfigNode last = null;
                    while (true)
                    {
                        ConfigNode n = FindConfigNodeIn(nodeStack.value, nodeType, nodeName, index++);
                        if (n == last || n == null)
                            break;
                        if (CheckConstraints(n, constraint))
                            return RecurseVariableSearch(path.Substring(nextSep + 1), nodeStack.Push(n), context);
                        last = n;
                    }
                    return null;
                }
                else
                {
                    // just get one node
                    ConfigNode n = FindConfigNodeIn(nodeStack.value, nodeType, nodeName, index);
                    if (n != null)
                        return RecurseVariableSearch(path.Substring(nextSep + 1), nodeStack.Push(n), context);
                    return null;
                }
            }

            // Value search

            Match match = parseVarKey.Match(path);
            if (!match.Success)
            {
                context.logger.Warning("Cannot parse variable search command: " + path);
                return null;
            }

            string valName = match.Groups[1].Value;

            int idx = 0;
            if (match.Groups[2].Success)
                int.TryParse(match.Groups[2].Value, out idx);

            ConfigNode.Value cVal = FindValueIn(nodeStack.value, valName, idx);
            if (cVal == null)
            {
                context.logger.Warning("Cannot find key " + valName + " in " + nodeStack.value.name);
                return null;
            }

            if (match.Groups[3].Success)
            {
                ConfigNode.Value newVal = new ConfigNode.Value(cVal.name, cVal.value);
                int.TryParse(match.Groups[3].Value, out int splitIdx);

                char sep = ',';
                if (match.Groups[4].Success)
                    sep = match.Groups[4].Value[0];
                string[] split = newVal.value.Split(sep);
                if (splitIdx < split.Length)
                    newVal.value = split[splitIdx];
                else
                    newVal.value = "";
                return newVal;
            }
            return cVal;
        }

        private static string ProcessVariableSearch(string value, NodeStack nodeStack, PatchContext context)
        {
            // value = #xxxx$yyyyy$zzzzz$aaaa$bbbb
            // There is 2 or more '$'
            if (value.Length > 0 && value[0] == '#' && value.IndexOf('$') != -1 && value.IndexOf('$') != value.LastIndexOf('$'))
            {
                //log("variable search input : =\"" + value + "\"");
                string[] split = value.Split('$');

                if (split.Length % 2 != 1)
                    return null;

                StringBuilder builder = new StringBuilder();
                builder.Append(split[0].Substring(1));

                for (int i = 1; i < split.Length - 1; i += 2)
                {
                    ConfigNode.Value result = RecurseVariableSearch(split[i], nodeStack, context);
                    if (result == null || result.value == null)
                        return null;
                    builder.Append(result.value);
                    builder.Append(split[i + 1]);
                }
                value = builder.ToString();
                //log("variable search output : =\"" + value + "\"");
            }
            return value;
        }

        private static string FindAndReplaceValue(
            ConfigNode mod,
            ref string valName,
            string value,
            ConfigNode newNode,
            Operator op,
            int index,
            out ConfigNode.Value origVal,
            PatchContext context,
            bool hasPosIndex = false,
            int posIndex = 0,
            bool hasPosStar = false,
            char seperator = ',')
        {
            origVal = FindValueIn(newNode, valName, index);
            if (origVal == null)
                return null;
            string oValue = origVal.value;

            string[] strArray = new string[] { oValue };
            if (hasPosIndex)
            {
                strArray = oValue.Split(new char[] { seperator }, StringSplitOptions.RemoveEmptyEntries);
                if (posIndex >= strArray.Length)
                {
                    context.progress.Error(context.patchUrl, "Invalid Vector Index!");
                    return null;
                }
            }
            string backupValue = value;
            while (posIndex < strArray.Length)
            {
                value = backupValue;
                oValue = strArray[posIndex];
                if (op != Operator.Assign)
                {
                    if (op == Operator.RegexReplace)
                    {
                        try
                        {
                            string[] split = value.Split(value[0]);

                            Regex replace = regexCache.Fetch(split[1], delegate
                            {
                                return new Regex(split[1]);
                            });

                            value = replace.Replace(oValue, split[2]);
                        }
                        catch (Exception ex)
                        {
                            context.progress.Exception(context.patchUrl, "Error - Failed to do a regexp replacement: " + mod.name + " : original value=\"" + oValue +
                                "\" regexp=\"" + value +
                                "\" \nNote - to use regexp, the first char is used to subdivide the string (much like sed)", ex);
                            return null;
                        }
                    }
                    else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out double s)
                             && double.TryParse(oValue, NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out double os))
                    {
                        switch (op)
                        {
                            case Operator.Multiply:
                                value = (os * s).ToString(CultureInfo.InvariantCulture);
                                break;

                            case Operator.Divide:
                                value = (os / s).ToString(CultureInfo.InvariantCulture);
                                break;

                            case Operator.Add:
                                value = (os + s).ToString(CultureInfo.InvariantCulture);
                                break;

                            case Operator.Subtract:
                                value = (os - s).ToString(CultureInfo.InvariantCulture);
                                break;

                            case Operator.Exponentiate:
                                value = Math.Pow(os, s).ToString(CultureInfo.InvariantCulture);
                                break;
                        }
                    }
                    else
                    {
                        context.progress.Error(context.patchUrl, "Error - Failed to do a maths replacement: " + mod.name + " : original value=\"" + oValue +
                            "\" operator=" + op + " mod value=\"" + value + "\"");
                        return null;
                    }
                }
                strArray[posIndex] = value;
                if (hasPosStar) posIndex++;
                else break;
            }
            value = String.Join(new string(seperator, 1), strArray);
            return value;
        }

        #endregion Applying Patches

        #region Condition checking

        // Split condiction while not getting lost in embeded brackets
        public static List<string> SplitConstraints(string condition)
        {
            condition = condition.RemoveWS() + ",";
            List<string> conditions = new List<string>();
            int start = 0;
            int level = 0;
            for (int end = 0; end < condition.Length; end++)
            {
                if ((condition[end] == ',' || condition[end] == '&') && level == 0)
                {
                    conditions.Add(condition.Substring(start, end - start));
                    start = end + 1;
                }
                else if (condition[end] == '[')
                    level++;
                else if (condition[end] == ']')
                    level--;
            }
            return conditions;
        }

        static readonly char[] contraintSeparators = { '[', ']' };

        public static bool CheckConstraints(ConfigNode node, string constraints)
        {
            constraints = constraints.RemoveWS();

            if (constraints.Length == 0)
                return true;

            List<string> constraintList = SplitConstraints(constraints);

            if (constraintList.Count == 1)
            {
                constraints = constraintList[0];

                string remainingConstraints = "";
                if (constraints.Contains(":HAS[", out int hasStart))
                {
                    hasStart += 5;
                    remainingConstraints = constraints.Substring(hasStart, constraintList[0].LastIndexOf(']') - hasStart);
                    constraints = constraints.Substring(0, hasStart - 5);
                }

                string[] splits = constraints.Split(contraintSeparators, 3);
                string type = splits[0].Substring(1);
                string name = splits.Length > 1 ? splits[1] : null;

                switch (constraints[0])
                {
                    case '@':
                    case '!':

                        // @MODULE[ModuleAlternator] or !MODULE[ModuleAlternator]
                        bool not = (constraints[0] == '!');

                        bool any = false;
                        int index = 0;
                        ConfigNode last = null;
                        while (true)
                        {
                            ConfigNode subNode = FindConfigNodeIn(node, type, name, index++);
                            if (subNode == last || subNode == null)
                                break;
                            any = any || CheckConstraints(subNode, remainingConstraints);
                            last = subNode;
                        }
                        if (last != null)
                        {
                            //print("CheckConstraints: " + constraints + " " + (not ^ any));
                            return not ^ any;
                        }
                        //print("CheckConstraints: " + constraints + " " + (not ^ false));
                        return not ^ false;

                    case '#':

                        // #module[Winglet]
                        if (node.HasValue(type) && WildcardMatchValues(node, type, name))
                        {
                            bool ret2 = CheckConstraints(node, remainingConstraints);
                            //print("CheckConstraints: " + constraints + " " + ret2);
                            return ret2;
                        }
                        //print("CheckConstraints: " + constraints + " false");
                        return false;

                    case '~':

                        // ~breakingForce[]  breakingForce is not present
                        // or: ~breakingForce[100]  will be true if it's present but not 100, too.
                        if (name == "" && node.HasValue(type))
                        {
                            //print("CheckConstraints: " + constraints + " false");
                            return false;
                        }
                        if (name != "" && WildcardMatchValues(node, type, name))
                        {
                            //print("CheckConstraints: " + constraints + " false");
                            return false;
                        }
                        bool ret = CheckConstraints(node, remainingConstraints);
                        //print("CheckConstraints: " + constraints + " " + ret);
                        return ret;

                    default:
                        //print("CheckConstraints: " + constraints + " false");
                        return false;
                }
            }

            bool ret3 = true;
            foreach (string constraint in constraintList)
            {
                ret3 = ret3 && CheckConstraints(node, constraint);
            }
            //print("CheckConstraints: " + constraints + " " + ret3);
            return ret3;
        }

        public static bool WildcardMatchValues(ConfigNode node, string type, string value)
        {
            double val = 0;
            bool compare = value != null && value.Length > 1 && (value[0] == '<' || value[0] == '>');
            compare = compare && double.TryParse(value.Substring(1), NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out val);

            string[] values = node.GetValues(type);
            for (int i = 0; i < values.Length; i++)
            {
                if (!compare && WildcardMatch(values[i], value))
                    return true;

                if (compare && double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture.NumberFormat, out double val2)
                    && ((value[0] == '<' && val2 < val) || (value[0] == '>' && val2 > val)))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool WildcardMatch(string s, string wildcard)
        {
            if (wildcard == null)
                return true;
            string pattern = "^" + Regex.Escape(wildcard).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";

            Regex regex = regexCache.Fetch(pattern, delegate
            {
                return new Regex(pattern);
            });
            return regex.IsMatch(s);
        }

        #endregion Condition checking

        #region Config Node Utilities

        private static void InsertNode(ConfigNode newNode, ConfigNode subMod, int index)
        {
            string modName = subMod.name;

            ConfigNode[] oldValues = newNode.GetNodes(modName);
            if (index < oldValues.Length)
            {
                newNode.RemoveNodes(modName);
                int i = 0;
                for (; i < index; ++i)
                    newNode.AddNode(oldValues[i]);
                newNode.AddNode(subMod);
                for (; i < oldValues.Length; ++i)
                    newNode.AddNode(oldValues[i]);
            }
            else
                newNode.AddNode(subMod);
        }

        private static void InsertValue(ConfigNode newNode, int index, string name, string value)
        {
            string[] oldValues = newNode.GetValues(name);
            if (index < oldValues.Length)
            {
                newNode.RemoveValues(name);
                int i = 0;
                for (; i < index; ++i)
                    newNode.AddValueSafe(name, oldValues[i]);
                newNode.AddValueSafe(name, value);
                for (; i < oldValues.Length; ++i)
                    newNode.AddValueSafe(name, oldValues[i]);
                return;
            }
            newNode.AddValueSafe(name, value);
        }

        //FindConfigNodeIn finds and returns a ConfigNode in src of type nodeType.
        //If nodeName is not null, it will only find a node of type nodeType with the value name=nodeName.
        //If nodeTag is not null, it will only find a node of type nodeType with the value name=nodeName and tag=nodeTag.
        public static ConfigNode FindConfigNodeIn(
            ConfigNode src,
            string nodeType,
            string nodeName = null,
            int index = 0)
        {
            List<ConfigNode> nodes = new List<ConfigNode>();
            int c = src.nodes.Count;
            for(int i = 0; i < c; ++i)
            {
                if (WildcardMatch(src.nodes[i].name, nodeType))
                    nodes.Add(src.nodes[i]);
            }
            int nodeCount = nodes.Count;
            if (nodeCount == 0)
                return null;
            if (nodeName == null)
            {
                if (index >= 0)
                    return nodes[Math.Min(index, nodeCount - 1)];
                return nodes[Math.Max(0, nodeCount + index)];
            }
            ConfigNode last = null;
            if (index >= 0)
            {
                for (int i = 0; i < nodeCount; ++i)
                {
                    if (nodes[i].HasValue("name") && WildcardMatch(nodes[i].GetValue("name"), nodeName))
                    {
                        last = nodes[i];
                        if (--index < 0)
                            return last;
                    }
                }
                return last;
            }
            for (int i = nodeCount - 1; i >= 0; --i)
            {
                if (nodes[i].HasValue("name") && WildcardMatch(nodes[i].GetValue("name"), nodeName))
                {
                    last = nodes[i];
                    if (++index >= 0)
                        return last;
                }
            }
            return last;
        }

        private static ConfigNode.Value FindValueIn(ConfigNode newNode, string valName, int index)
        {
            ConfigNode.Value v = null;
            for (int i = 0; i < newNode.values.Count; ++i)
            {
                if (WildcardMatch(newNode.values[i].name, valName))
                {
                    v = newNode.values[i];
                    if (--index < 0)
                        return v;
                }
            }
            return v;
        }

        #endregion Config Node Utilities
    }
}
