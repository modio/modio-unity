using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ICSharpCode.SharpZipLib.Zip;
using Modio.Users;
using Modio.Errors;
using Modio.Extensions;
using Modio.Mods;
using Newtonsoft.Json;

namespace Modio.FileIO
{
    /// <summary>
    /// SystemIO Implementation of <see cref="IModioDataStorage"/>
    /// </summary>
    public class BaseDataStorage : IModioDataStorage
    {
        protected bool Initialized;
        protected bool IsShuttingDown;

        protected long GameId;
        protected string Root;
        protected string UserRoot;

        const int SHUTDOWN_WAIT_TIMEOUT_SECONDS = 30;

        protected int OngoingTaskCount;
        protected CancellationTokenSource ShutdownTokenSource;
        protected CancellationToken ShutdownToken;
        protected readonly Dictionary<string, TaskCompletionSource<Error>> ActiveFileHandlesDictionary =
            new Dictionary<string, TaskCompletionSource<Error>>();
        static bool _deleteDataOnShutdown;

        bool IModioDataStorage.DeleteDataOnShutdown
        {
            get => _deleteDataOnShutdown;
            set => _deleteDataOnShutdown = value;
        }

        public virtual async Task<Error> Init()
        {
            ModioLog.Verbose?.Log($"Initializing DataStorage");
            await SetupRootPaths();

            OngoingTaskCount = 0;
            ShutdownTokenSource = new CancellationTokenSource();
            ShutdownToken = ShutdownTokenSource.Token;

            IsShuttingDown = false;
            Initialized = true;

            MigrateLegacyModInstalls();
            
            ModioLog.Verbose?.Log($"Finished initializing DataStorage");
            
            return Error.None;
        }

        protected virtual async Task SetupRootPaths()
        {
            ModioLog.Verbose?.Log($"Setting up root paths");
            
            GameId = ModioServices.Resolve<ModioSettings>().GameId;
            Root = 
                $"{Path.Combine(ModioServices.Resolve<IModioRootPathProvider>().Path, "mod.io", GameId.ToString())}{Path.DirectorySeparatorChar}";
            UserRoot
                = $"{Path.Combine(await ModioServices.Resolve<IModioRootPathProvider>().GetUserPath(), "mod.io", GameId.ToString())}{Path.DirectorySeparatorChar}";
            
            ModioLog.Verbose?.Log($"Finished setting up root paths");
        }

        public virtual async Task Shutdown()
        {
            var shutdownTimer = new Stopwatch();
            shutdownTimer.Start();

            ModioLog.Verbose?.Log($"Shutting down {typeof(BaseDataStorage)}");

            // We only need to cancel download & install operations
            // Any data writing should continue to the end for plugin stability
            IsShuttingDown = true;
            ShutdownTokenSource?.Cancel();

            while (OngoingTaskCount > 0)
            {
                if (shutdownTimer.Elapsed.TotalSeconds > SHUTDOWN_WAIT_TIMEOUT_SECONDS)
                {
                    ModioLog.Error?.Log(
                        $"{typeof(BaseDataStorage)} timed out after {SHUTDOWN_WAIT_TIMEOUT_SECONDS}s waiting for "
                        + $"{OngoingTaskCount} ongoing task(s); continuing shutdown"
                    );
                    break;
                }

                await Task.Yield();
            }

            if (_deleteDataOnShutdown)
            {
                await DeleteAllGameData();
                _deleteDataOnShutdown = false;
            }

            shutdownTimer.Stop();
            ModioLog.Verbose?.Log($"{typeof(BaseDataStorage)} took {shutdownTimer.Elapsed.Milliseconds}ms to shut down");
        }

        [ModioDebugMenu]
        public static void DebugDeleteAllGameData()
        {
            ModioClient.DataStorage.DeleteAllGameData();
            User.LogOut().ForgetTaskSafely();
        }

        public virtual Task<Error> DeleteAllGameData()
        {
            if (!Initialized) return Task.FromResult(new Error(ErrorCode.NOT_INITIALIZED));

            Error error = DeleteDirectoryAndContents(Root);
            if (error) return Task.FromResult(error);
            
            error = DeleteDirectoryAndContents(UserRoot);
            if (error) return Task.FromResult(error);

            return Task.FromResult(Error.None);
        }

#region Basic Classes

        protected virtual async Task<(Error error, T result)> ReadData<T>(string filePath)
        {
            if (!Initialized)
                return (new Error(ErrorCode.NOT_INITIALIZED), default(T));
            
            (Error error, string json) = await ReadTextFile(filePath);

            if (error)
            {
                ModioLog.Message?.Log(
                    $"Error reading the {typeof(T).Name} file at path {filePath}: {error.GetMessage()}"
                );

                return (error, default(T));
            }

            try
            {
                var output = JsonConvert.DeserializeObject<T>(json);
                
                if (output == null)
                    return (new Error(ErrorCode.READ_ERROR), default(T));
                
                return (error, output);
            }
            catch (Exception exception)
            {
                return (new ErrorException(exception), default(T));
            }
        }

        protected virtual async Task<Error> WriteData<T>(T data, string filePath)
        {
            if (!Initialized)
                return new Error(ErrorCode.NOT_INITIALIZED);
            
            if (data == null) return new Error(ErrorCode.BAD_PARAMETER);

            string json = JsonConvert.SerializeObject(data, Formatting.Indented);

            Error error = await WriteTextFile(filePath, json);

            if (error)
                ModioLog.Error?.Log($"Error writing the {typeof(T).Name} file at path {filePath}: {error.GetMessage()}");

            return error;
        }


        protected async Task<Error> DeleteData(string filePath)
        {
            if (!Initialized)
                return new Error(ErrorCode.NOT_INITIALIZED);
            
            if (ActiveFileHandlesDictionary.TryGetValue(filePath, out TaskCompletionSource<Error> task))
                await task.Task;
            
            Error error = DeleteFile(filePath);

            if (error)
                ModioLog.Error?.Log($"Error deleting [{GameId}] game data: {error.GetMessage()}\nAt: {filePath}");

            return error;
        }

#endregion

#region Game Data

        public virtual Task<(Error error, GameData result)> ReadGameData()
            => ReadData<GameData>(GetGameDataFilePath());

        public virtual Task<Error> WriteGameData(GameData gameData)
            => WriteData(gameData, GetGameDataFilePath());

        public virtual Task<Error> DeleteGameData() => DeleteData(GetGameDataFilePath());

#endregion

#region Mod Index

        public virtual Task<(Error error, ModIndex index)> ReadIndexData()
            => ReadData<ModIndex>(GetIndexFilePath());

        public virtual Task<Error> WriteIndexData(ModIndex index) => WriteData(index, GetIndexFilePath());

        public virtual Task<Error> DeleteIndexData() => DeleteData(GetIndexFilePath());

#endregion

#region User Data

        public virtual Task<(Error error, UserSaveObject result)> ReadUserData(string localUserId)
            => ReadData<UserSaveObject>(GetUserDataFilePath(localUserId));

        public virtual Task<Error> WriteUserData(UserSaveObject userObject) => WriteData(
            userObject,
            GetUserDataFilePath(userObject.LocalUserId)
        );

        public virtual Task<Error> DeleteUserData(string localUserId) => DeleteData(GetUserDataFilePath(localUserId));

        public virtual async Task<(Error error, UserSaveObject[] results)> ReadAllSavedUserData()
        {
            if (!Initialized)
                return (new Error(ErrorCode.NOT_INITIALIZED), Array.Empty<UserSaveObject>());
            
            Error error = Error.None;
            var output = new List<UserSaveObject>();

            if (!Directory.Exists(Root)) 
                return (new Error(ErrorCode.DIRECTORY_NOT_FOUND), Array.Empty<UserSaveObject>());

            try
            {
                foreach (string localUserId in Directory.GetFiles(Root)
                                                        .Where(fileName => fileName.Contains("_user_data"))
                                                        .Select(Path.GetFileName)
                                                        .Select(fileName => fileName.Split('_')[0]))
                {
                    (Error error, UserSaveObject result) currentUserData = await ReadUserData(localUserId);

                    if (currentUserData.error) continue;

                    output.Add(currentUserData.result);
                }

                return (error, output.ToArray());
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception reading all User Data files : {exception}");

                return (new ErrorException(exception), Array.Empty<UserSaveObject>());
            }
        }

#endregion

#region Modfile

        public virtual async Task<Error> DownloadModFileFromStream(
            long modId,
            long modfileId,
            Stream downloadStream,
            string md5Hash,
            CancellationToken token
        ) {
            string filePath = GetModfilePath(modId, modfileId);
            Error error = CreateDirectory(filePath);

            if (error)
            {
                ModioLog.Error?.Log($"Error attempting download Modfile: {error.GetMessage()}\nAt:{filePath}");

                if (downloadStream != null)
                    await downloadStream.DisposeAsync();
                
                return error;
            }

            var buffer = new byte[1024 * 1024]; // 1MB

            OngoingTaskCount++;

            try
            {
                // We create a combined token to listen for either shutdown or cancel
                using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(token, ShutdownToken);
                token = combinedCts.Token;

                using var md5 = MD5.Create();

                Mod mod = Mod.Get(modId);
                ModInstallProgressTracker tracker = mod.File == null ? null : new ModInstallProgressTracker(
                    mod,
                    mod.File.ArchiveFileSize
                );
                
                Stream writerStream = CreateFileStream(filePath, FileMode.Create); 
                
                int totalBytesRead = 0;
                await using (writerStream)
                {
                    int bytesRead;

                    while ((bytesRead = await downloadStream.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                    {
                        token.ThrowIfCancellationRequested();

                        totalBytesRead += bytesRead;
                        tracker?.SetBytesRead(bytesRead);

                        md5.TransformBlock(buffer, 0, bytesRead, null, 0);
                        await writerStream.WriteAsync(buffer, 0, bytesRead, token);
                    }
                }

                md5.TransformFinalBlock(buffer, 0, 0);
                string actualMd5Hash = BitConverter.ToString(md5.Hash).Replace("-", "").ToLowerInvariant();

                if (!string.Equals(md5Hash, actualMd5Hash))
                {
                    ModioLog.Error?.Log($"Validation failed for Modfile: At {filePath}");
                    error = new ModValidationError(ModValidationErrorCode.MD5DOES_NOT_MATCH);
                    Error deleteFileError = await DeleteModfile(modId, modfileId);

                    if (deleteFileError) error = deleteFileError;

                    return error;
                }
            }
            catch (TaskCanceledException exception)
            {
                ModioLog.Verbose?.Log($"Cancelled downloading Modfile: {exception}\nAt:{filePath}");

                error = new Error(IsShuttingDown ? ErrorCode.SHUTTING_DOWN : ErrorCode.OPERATION_CANCELLED);
                Error deleteFileError = DeleteFile(filePath);

                if (deleteFileError) error = deleteFileError;

                return error;
            }
            catch (OperationCanceledException exception)
            {
                ModioLog.Verbose?.Log($"Cancelled downloading Modfile: {exception}\nAt:{filePath}");

                error = new Error(IsShuttingDown ? ErrorCode.SHUTTING_DOWN : ErrorCode.OPERATION_CANCELLED);
                Error deleteFileError = DeleteFile(filePath);

                if (deleteFileError) error = deleteFileError;

                return error;
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception attempting to download Modfile: {exception}\nAt:{filePath}");

                error = new ErrorException(exception);
                Error deleteFileError = DeleteFile(filePath);

                if (deleteFileError) error = deleteFileError;

                return error;
            }
            finally
            {
                await downloadStream.DisposeAsync();
                OngoingTaskCount--;
            }

            return error;
        }

        protected virtual Stream CreateFileStream(string filePath, FileMode mode)
            => new FileStream(
                filePath,
                mode,
                FileAccess.ReadWrite,
                FileShare.None
            );

        /// <summary>
        /// Calculate a MD5 Hash
        /// </summary>
        /// <param name="filePath"></param>
        /// <param name="buffer"></param>
        /// <returns></returns>
        public static async Task<byte[]> CalculateMd5Hash(string filePath, byte[] buffer)
        {
            using MD5 md5 = MD5.Create();
            int bytesRead;

            await using Stream stream = File.OpenRead(filePath);

            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                md5.TransformBlock(buffer, 0, bytesRead, null, 0);
            }

            md5.TransformFinalBlock(buffer, 0, 0);
            return md5.Hash;
        }

        public virtual Task<Error> DeleteModfile(long modId, long modfileId)
        {
            string filePath = GetModfilePath(modId, modfileId);

            Error error = DeleteFile(filePath);

            if (error) ModioLog.Error?.Log($"Error deleting Modfile {modId}: {error.GetMessage()}\nAt: {filePath}");

            return Task.FromResult(error);
        }

        public virtual Task<(Error error, List<(long modId, long modfileId)> results)> ScanForModfiles()
        {
            // If directory doesn't exist we don't bother scanning as it's yet to be created
            if (!Directory.Exists(Path.Combine(Root, "Modfiles"))) 
                return Task.FromResult((Error.None, new List<(long, long)>()));

            try
            {
                string[] allFiles = Directory.GetFiles(Path.Combine(Root, "Modfiles"));

                var validPaths = new List<(long modId, long modfileId)>();

                foreach (string path in allFiles)
                {
                    if (!path.EndsWith("_modfile.zip")) continue;

                    string fileName = Path.GetFileName(path);
                    string[] nameComponents = fileName.Split('_');

                    if (nameComponents.Length == 3 && // "{modId}_{modfileId}_modfile.zip"
                        long.TryParse(nameComponents[0], out long modId) &&
                        long.TryParse(nameComponents[1], out long modfileId))
                        validPaths.Add((modId, modfileId));
                    else
                        ModioLog.Message?.Log($"Invalid Modfile name: [{fileName}], skipping");
                }

                return Task.FromResult((Error.None, validPaths));
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception scanning Modfiles: {exception}");

                return Task.FromResult(((Error)new ErrorException(exception), new List<(long, long)>()));
            }
        }

#endregion

#region Installation

        public virtual async Task<Error> InstallMod(Mod mod, long modfileId, CancellationToken token)
        {
            string modFilePath = GetModfilePath(mod.Id, modfileId);

            Error error = Error.None;

            if (!DoesFileExist(modFilePath)) error = new Error(ErrorCode.FILE_NOT_FOUND);

            if (!await IsThereEnoughSpaceForExtracting(modFilePath)) error = new Error(ErrorCode.INSUFFICIENT_SPACE);

            if (error)
            {
                ModioLog.Error?.Log($"Unable to install mod: {error.GetMessage()}\nModfile Path:{modFilePath}");
                return error;
            }

            Stream fileStream = File.Open(modFilePath, FileMode.Open);

            error = await InstallModFromStream(mod, modfileId, fileStream, null, token);

            if (error.Code is not ErrorCode.OPERATION_CANCELLED
                              and not ErrorCode.BAD_PARAMETER
                              and not ErrorCode.SHUTTING_DOWN)
                await DeleteModfile(mod.Id, modfileId);

            return error;
        }
        
        public virtual async Task<Error> InstallModFromStream(
            Mod mod,
            long modfileId,
            Stream stream,
            string md5Hash,
            CancellationToken token
        )
        {
            
            Error error = Error.None;

            string temporaryDirectoryPath = GetTemporaryInstallPath(mod.Id, modfileId);
            string installDirectoryPath = GetInstallPath(mod.Id, modfileId);
            Error directoryError = CreateDirectory(temporaryDirectoryPath);
            if (directoryError) error = directoryError;
            
            ModioLog.Message?.Log($"Installing Modfile {mod} to {installDirectoryPath}");

            if (mod.File == null)
            {
                ModioLog.Error?.Log($"Mod {mod.Id} has no file information, cannot install.");
                await stream.DisposeAsync();
                return new Error(ErrorCode.BAD_PARAMETER);
            }
            
            if (error)
            {
                ModioLog.Error?.Log(
                    $"Unable to install mod: {error.GetMessage()}\nInstall Path:{installDirectoryPath}\nTemp Path:{temporaryDirectoryPath}\n"
                );

                if(stream != null)
                    await stream.DisposeAsync();

                return error;
            }

            OngoingTaskCount++;

            try
            {
                using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(token, ShutdownToken);
                token = combinedCts.Token;

                error = await InstallModFromStreamToTempDirectory(mod, stream, md5Hash, token, temporaryDirectoryPath);
            }
            catch (TaskCanceledException)
            {
                error = LogTaskCancelAndCleanup();
                return error;
            }
            catch (OperationCanceledException)
            {
                error = LogTaskCancelAndCleanup();
                return error;
            }
            catch ( AggregateException aggregateException)
            {
                if(aggregateException.InnerExceptions.Any(ex => ex is TaskCanceledException or OperationCanceledException))
                {
                    error = LogTaskCancelAndCleanup();
                    return error;
                }

                ModioLog.Error?.Log(
                    $"Error installing mod: {aggregateException}\nInstall Path: {installDirectoryPath}\nTemp Path: {temporaryDirectoryPath}\n"
                );

                error = new Error(IsShuttingDown ? ErrorCode.SHUTTING_DOWN : ErrorCode.UNKNOWN);
                
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log(
                    $"Error installing mod: {exception}\nInstall Path: {installDirectoryPath}\nTemp Path: {temporaryDirectoryPath}\n"
                );

                error = new Error(IsShuttingDown ? ErrorCode.SHUTTING_DOWN : ErrorCode.UNKNOWN);
            }
            finally
            {
                OngoingTaskCount--;
            }

            if (error)
            {
                if (!error.IsSilent) ModioLog.Error?.Log($"Extraction operation for Modfile {mod.Id} aborted.");
                Error cleanupError = DeleteDirectoryAndContents(temporaryDirectoryPath);

                if (cleanupError)
                    ModioLog.Message?.Log(
                        $"Error cleaning up temporary download location: {cleanupError.GetMessage()}\nAt: {temporaryDirectoryPath}"
                    );

                return error;
            }

            OngoingTaskCount++;

            try
            {
                return MoveTempInstallToCorrectLocation(mod, installDirectoryPath, temporaryDirectoryPath);
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log(
                    $"Exception moving extracted files: {exception}\nFrom: {temporaryDirectoryPath}\nTo: {installDirectoryPath}"
                );

                return new ErrorException(exception);
            }
            finally
            {
                OngoingTaskCount--;
            }

            Error LogTaskCancelAndCleanup()
            {
                error = new Error(IsShuttingDown ? ErrorCode.SHUTTING_DOWN : ErrorCode.OPERATION_CANCELLED);

                ModioLog.Verbose?.Log(
                    $"Cancelled installing mod: \nInstall Path: {installDirectoryPath}\nTemp Path: {temporaryDirectoryPath}\n"
                );

                Error cleanupError = DeleteDirectoryAndContents(temporaryDirectoryPath);

                if (cleanupError)
                    ModioLog.Message?.Log(
                        $"Error cleaning up temporary download location: {cleanupError.GetMessage()}\nAt: {temporaryDirectoryPath}"
                    );
                return error;
            }
        }

        protected virtual async Task<Error> InstallModFromStreamToTempDirectory(Mod mod, Stream stream, string md5Hash, CancellationToken token,
                                                                                                  string temporaryDirectoryPath)
        {
            await using var md5Stream = new MD5ComputingStreamWrapper(stream);
            await using var zipStream = new ModioZipInputStream(md5Stream);
            zipStream.IsStreamOwner = false;

            // ReSharper disable once AccessToDisposedClosure
            // tracker won't outlive the scope
            var tracker = new ModInstallProgressTracker(
                mod,
                mod.File.FileSize,
                () => md5Stream.TotalBytesRead
            );

            var writtenEntries = new Dictionary<string, ZipEntry>();

            long declaredLimit = GetDeclaredExtractionLimit(mod);
            long freeSpace = GetAvailableFreeSpace();
            zipStream.MaxDecompressedBytes = freeSpace > 0 ? Math.Min(declaredLimit, freeSpace) : declaredLimit;

            // Run the extraction on a background thread
            // Note this isn't just an optimisation; this extract can lock the thread
            // which will freeze unityWebRequest downloads if on the main thread
            Error error = await CatchDecompressedSizeLimit(mod, declaredLimit, () => Task.Run(async () =>
            {
                while (zipStream.GetNextEntryWithBackTrack() is { } entry)
                {
                    token.ThrowIfCancellationRequested();

                    if (entry.IsDirectory)
                        continue;

                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    string entryFilePath = $@"{temporaryDirectoryPath}{entry.Name}";
                    long crc = 0;
                    Error extractFileError;

                    // Validate here rather than only in ExtractFileFromZipStream, so platform overrides of that
                    // method can't skip the check.
                    if (ZipEntryPathValidator.IsSafeEntryName(entry.Name)
                        && ZipEntryPathValidator.IsPathInsideDirectory(temporaryDirectoryPath, entryFilePath))
                        (extractFileError, crc) = await ExtractFileFromZipStream(
                            zipStream,
                            entry,
                            entryFilePath,
                            tracker,
                            token
                        );
                    else
                    {
                        ModioLog.Error?.Log($"Invalid file path detected in zip entry: {entry.Name}");
                        extractFileError = new Error(ErrorCode.BAD_PARAMETER);
                    }

                    if (extractFileError)
                    {
                        Error cleanupError = DeleteDirectoryAndContents(temporaryDirectoryPath);

                        if (cleanupError)
                            ModioLog.Message?.Log(
                                $"Error cleaning up temporary download location: {cleanupError.GetMessage()}\nAt: {temporaryDirectoryPath}"
                            );

                        return extractFileError;
                    }

                    //update the entry with the extracted CRC
                    entry.Crc = crc;
                    
                    writtenEntries[entry.Name] = entry;
                }

                return Error.None;
            }));

            if (error)
                return error;

            await zipStream.ReadUntilEndAsync(token);
            string rawMd5Hash = await md5Stream.GetMD5HashAsync(token);
            string actualMd5Hash = rawMd5Hash.Replace("-", "").ToLowerInvariant();

            if (actualMd5Hash != md5Hash && !string.IsNullOrEmpty(md5Hash))
            {
                ModioLog.Error?.Log(
                    $"Error installing mod: md5 mismatch\n{actualMd5Hash} != {md5Hash}\nTemp Path: {temporaryDirectoryPath}\n"
                );

                error = new Error(ErrorCode.MD5DOES_NOT_MATCH);
            }
            else
                error = await ValidateZipEntries(zipStream, writtenEntries.Values.ToList(), temporaryDirectoryPath);

            return error;
        }

        /// <summary>
        /// The most bytes a modfile may extract to, before free space is considered. Mods are extracted while they
        /// download, so the archive's central directory isn't available yet; the size the mod.io API declares for
        /// the modfile is used instead, with some slack. Returns <see cref="long.MaxValue"/> when no size is declared.
        /// </summary>
        protected virtual long GetDeclaredExtractionLimit(Mod mod) => GetDeclaredExtractionLimit(mod.File?.FileSize ?? 0);

        internal static long GetDeclaredExtractionLimit(long declared)
        {
            const long MIN_SLACK_BYTES = 1024 * 1024;

            if (declared <= 0)
                return long.MaxValue;

            long slack = Math.Max(declared / 100, MIN_SLACK_BYTES);

            return declared > long.MaxValue - slack ? long.MaxValue : declared + slack;
        }

        /// <summary>
        /// Turns a <see cref="DecompressedSizeLimitException"/> from <paramref name="extract"/> into an
        /// <see cref="Error"/>: out of space when free space was the tighter limit, otherwise a corrupt archive.
        /// </summary>
        static async Task<Error> CatchDecompressedSizeLimit(Mod mod, long declaredLimit, Func<Task<Error>> extract)
        {
            try
            {
                return await extract();
            }
            catch (DecompressedSizeLimitException exception)
            {
                bool outOfSpace = !exception.IsEntryLimit && exception.Limit < declaredLimit;

                string reason = outOfSpace ? "not enough free space to extract"
                    : exception.IsEntryLimit ? "an entry is larger than its local header size"
                    : "archive is larger than its declared size";

                ModioLog.Error?.Log($"Error installing mod {mod.Id}: {reason} (limit {exception.Limit} bytes)");

                return new Error(outOfSpace ? ErrorCode.INSUFFICIENT_SPACE : ErrorCode.CRCDOES_NOT_MATCH);
            }
        }

        /// <summary>
        /// Validates the entries in the zip stream against the entries that were written during extraction.
        /// </summary>
        /// <param name="zipStream">The zip stream to validate.</param>
        /// <param name="writtenEntries">The list of entries that were written during extraction.</param>
        /// <param name="path">The path where the files were extracted.</param>
        /// <returns>Error.None if validation is successful, otherwise an error indicating the issue.</returns>
        async Task<Error> ValidateZipEntries(ModioZipInputStream zipStream, List<ZipEntry> writtenEntries, string path)
        {
            Error error = Error.None;

            var centralDirectoryEntries = zipStream.GetEocdEntries();
            
            foreach (ZipEntry writtenEntry in writtenEntries)
            {
                ZipEntry matching = centralDirectoryEntries.FirstOrDefault(e=> !e.IsDirectory && e.Name == writtenEntry.Name);
                
                if (matching == null)
                {
                    ModioLog.Warning?.Log(
                        $"Extracted file not in central directory: {writtenEntry.Name}\n"
                        + $"Deleting file at: {path}{writtenEntry.Name}"
                    );

                    error = DeleteFile($@"{path}{writtenEntry.Name}");

                    if (error)
                        return error;
                }
                else if (matching.Crc != writtenEntry.Crc)
                {
                    ModioLog.Error?.Log(
                        $"Error installing: crc mismatch {writtenEntry.Crc} != {matching.Crc}"
                    );

                    error = new Error(ErrorCode.CRCDOES_NOT_MATCH);
                }
                else if (matching.Offset != writtenEntry.Offset)
                {
                    ModioLog.Error?.Log(
                        $"Error installing: offset in zip not what expected! {writtenEntry.Offset} != {matching.Offset}"
                    );

                    error = new Error(ErrorCode.CRCDOES_NOT_MATCH);
                }
                else
                {
                    ModioLog.Warning?.Log($"Found entry {matching.Name} at {matching.Offset}");
                }
            }

            return error;
        }

        protected virtual Error MoveTempInstallToCorrectLocation(Mod mod, string installDirectoryPath, string temporaryDirectoryPath)
        {
            if (DoesDirectoryExist(installDirectoryPath)) 
                DeleteDirectoryAndContents(installDirectoryPath);

            // This ensures Root/Installed exists
            string parentPath = Path.GetDirectoryName(installDirectoryPath);

            if (!DoesDirectoryExist(parentPath))
            {
                Error error = CreateDirectory(parentPath);
                    
                if (error)
                {
                    if (!error.IsSilent) ModioLog.Error?.Log($"Install operation for Modfile {mod.Id} aborted. Failed to create directory {parentPath} with error {error}");
                    return error;
                }
            }

            Directory.Move(temporaryDirectoryPath, installDirectoryPath);
            
            return Error.None;
        }

        protected virtual async Task<(Error error, long crc)> ExtractFileFromZipStream(
            ZipInputStream zipStream,
            ZipEntry entry,
            string filePath,
            ModInstallProgressTracker progressTracker,
            CancellationToken token
        )
        {
            if (!ZipEntryPathValidator.IsSafeEntryName(entry.Name))
            {
                ModioLog.Error?.Log($"Invalid file path detected in zip entry: {entry.Name}");
                return (new Error(ErrorCode.BAD_PARAMETER),0);
            }
            if (!DoesDirectoryExist(filePath))
            {
                Error error = CreateDirectory(filePath);

                if (error)
                {
                    if (!error.IsSilent) ModioLog.Error?.Log($"Extraction operation for mod aborted. Failed to create directory {filePath} with error {error}");

                    return (error, 0);
                }
            }

            await using Stream writerStream = CreateFileStream(filePath, FileMode.Create);
            await using CRCComputingStreamWrapper crcStream = CRCComputingStreamWrapper.WriteOnly(writerStream);
            
            var buffer = new byte[1024 * 1024]; // 1 MB

            await using (crcStream)
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int readSize = await zipStream.ReadAsync(buffer, 0, buffer.Length, token);
                    progressTracker?.Update();

                    if (readSize > 0)
                        await crcStream.WriteAsync(buffer, 0, readSize, token);
                    else
                        break;
                    
                }
            return (Error.None, crcStream.GetCrcValue());
        }

        public virtual Task<Error> DeleteInstalledMod(Mod mod, long modfileId)
        {
            string directoryPath = GetInstallPath(mod.Id, modfileId);

            Error error = DeleteDirectoryAndContents(directoryPath);

            if (error)
                ModioLog.Error?.Log($"Error deleting installed mod {mod}: {error.GetMessage()}\nAt: {directoryPath}");

            return Task.FromResult(error);
        }

        public virtual Task<(Error error, List<(long modId, long modfileId)> results)> ScanForInstalledMods()
        {
            try
            {
                var validPaths = new List<(long modId, long modfileId)>();

                foreach ((Error error, string path) in IterateDirectoriesInDirectory(Path.Combine(Root, "mods")))
                {
                    if (error) continue;

                    string fileName = Path.GetFileName(path);
                    string[] nameComponents = fileName.Split('_');

                    if (nameComponents.Length == 2 &&
                        long.TryParse(nameComponents[0], out long modId) &&
                        long.TryParse(nameComponents[1], out long modfileId))
                        validPaths.Add((modId, modfileId));
                    else
                        ModioLog.Message?.Log($"Invalid Install name: [{fileName}], skipping");
                }

                return Task.FromResult((Error.None, validPaths));
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception scanning Mod Installations: {exception}");

                return Task.FromResult(((Error)new ErrorException(exception), new List<(long, long)>()));
            }
        }

        protected virtual void MigrateLegacyModInstalls()
        {
            MigrateLegacyModInstalls(Path.Combine(Root, "Installed"));
        }

        protected void MigrateLegacyModInstalls(string legacyDirectoryPath)
        {
            try
            {
                foreach ((Error error, string legacyPath) in IterateDirectoriesInDirectory(legacyDirectoryPath))
                {
                    if (error) continue;

                    string fileName = Path.GetFileName(legacyPath);
                    string[] nameComponents = fileName.Split('_');

                    if (nameComponents.Length != 2
                        || !long.TryParse(nameComponents[0], out long modId)
                        || !long.TryParse(nameComponents[1], out long modfileId))
                    {
                        ModioLog.Message?.Log($"Invalid Install name in legacy folder: [{fileName}], skipping");
                        continue;
                    }

                    string newPath = GetInstallPath(modId, modfileId);

                    if (Directory.Exists(newPath))
                    {
                        ModioLog.Message?.Log($"Deleting redundant legacy folder: {newPath}");
                        Directory.Delete(legacyPath, true);
                    }
                    else
                    {
                        ModioLog.Message?.Log($"Moving legacy folder: {legacyPath} to {newPath}");
                        //Ensure the parent directory exists
                        CreateDirectory(Path.GetFullPath(Path.Combine(newPath, "..") + Path.DirectorySeparatorChar));
                        Directory.Move(legacyPath, newPath);
                    }
                }
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception scanning legacy Mod Installations: {exception}");
            }
        }

#endregion

#region Images

        // Paths can easily be replaced with Uris that FileIO then generates a filepath with
        public virtual async Task<(Error error, byte[] result)> ReadCachedImage(Uri serverPath)
        {
            if (serverPath == null) return (new Error(ErrorCode.BAD_PARAMETER), null);

            string path = GetImageDataFilePath(serverPath);

            Error error;
            byte[] output = Array.Empty<byte>();

            if (string.IsNullOrEmpty(path)) return (new Error(ErrorCode.FILE_NOT_FOUND), output);
            Error validPathError = IsValidPath(path);
            if (validPathError) return (validPathError, output);
            
            if (!DoesFileExist(path)) return (new Error(ErrorCode.FILE_NOT_FOUND), output);

            (error, output) = await ReadFile(path);

            if (error) ModioLog.Warning?.Log($"Error reading image: {error.GetMessage()}\nAt: {path}");

            return (error, output);
        }

        public virtual async Task<Error> WriteCachedImage(Uri serverPath, byte[] data)
        {
            if (serverPath == null) return new Error(ErrorCode.BAD_PARAMETER);

            string path = GetImageDataFilePath(serverPath);

            if (data == null) return new Error(ErrorCode.BAD_PARAMETER);
            Error validPathError = IsValidPath(path);
            if (validPathError) return validPathError;
            
            Error error = await WriteFile(path, data, data.Length);

            if (error) ModioLog.Warning?.Log($"Error writing image: {error.GetMessage()}\nAt: {path}");

            return error;
        }

        public virtual Task<Error> DeleteCachedImage(Uri serverPath)
        {
            if (serverPath == null) return Task.FromResult(new Error(ErrorCode.BAD_PARAMETER));

            string path = GetImageDataFilePath(serverPath);

            Error error = DeleteFile(path);

            if (error) ModioLog.Warning?.Log($"Error deleting image: {error.GetMessage()}\nAt: {path}");

            return Task.FromResult(error);
        }

#endregion

#region Drive Space

        public virtual Task<bool> IsThereAvailableFreeSpaceFor(long tempBytes, long persistentBytes)
            => Task.FromResult(IsThereEnoughDiskSpaceFor(tempBytes + persistentBytes));
        //Either download plus install, or temp extracted plus copy

        public virtual Task<bool> IsThereAvailableFreeSpaceForModfile(long bytes)
            => Task.FromResult(IsThereEnoughDiskSpaceFor(bytes));

        public virtual Task<long> GetAvailableFreeSpaceForModfile() => Task.FromResult(GetAvailableFreeSpace());

        public virtual Task<bool> IsThereAvailableFreeSpaceForModInstall(long bytes)
            => Task.FromResult(IsThereEnoughDiskSpaceFor(bytes));

        public virtual Task<long> GetAvailableFreeSpaceForModInstall() => Task.FromResult(GetAvailableFreeSpace());

#endregion

        //Theoretically we can check the mod class rather than needing to do this
        protected virtual async Task<bool> IsThereEnoughSpaceForExtracting(string archiveFilePath)
        {
            if (!DoesFileExist(archiveFilePath)) return new Error(ErrorCode.FILE_NOT_FOUND);

            await using Stream fileStream = File.Open(archiveFilePath, FileMode.Open);
            await using var stream = new ZipInputStream(fileStream);
            long uncompressedSize = 0;

            while (stream.GetNextEntry() is { } entry)
                if (entry.Size == -1)
                    // Extraction caps the bytes actually written, so an unknown size can't overrun the disk
                    ModioLog.Verbose?.Log($"Size unknown for file in zip: [{entry.Name}]");
                else
                    uncompressedSize += entry.Size;

            return await IsThereAvailableFreeSpaceForModInstall(uncompressedSize);
        }

        protected virtual bool IsThereEnoughDiskSpaceFor(long bytes)
        {
            var spaceAvailable = GetAvailableFreeSpace();
            return spaceAvailable <= 0 || bytes < spaceAvailable;
        }

        protected virtual long GetAvailableFreeSpace()
        {
            if (ModioClient.Settings.TryGetPlatformSettings(out ModioDiskTestSettings settings)
                && settings.OverrideDiskSpaceRemaining)
                return settings.BytesRemaining;

            //plugin likely isn't initialized yet
            if (!Initialized) return 0;
            
            // IL2CPP does not support DriveInfo.AvailableFreeSpace. Because of this, we have to implement our own
            // methods of checking storage for each platform
            
#if ENABLE_IL2CPP && (UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN)
            GetDiskFreeSpaceEx(Root, out ulong availableBytesUlong, out _, out _);
            long availableBytes = (long)availableBytesUlong;
#else
            var drive = new DriveInfo(Path.GetPathRoot(Root));
            long availableBytes = drive.AvailableFreeSpace;
#endif
            return availableBytes;
        }
        
#if ENABLE_IL2CPP && (UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN)
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern bool GetDiskFreeSpaceEx(
            string directory,
            out ulong freeBytesAvailable,
            out ulong totalNumberOfBytes,
            out ulong totalNumberOfFreeBytes
        );
#endif

        protected virtual Error IsValidPath(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return new Error(ErrorCode.BAD_PARAMETER);

            try
            {
                string fullPath = Path.GetFullPath(filePath);
                string root = Path.GetPathRoot(fullPath);

                if (root != "/" && string.IsNullOrEmpty(root.Trim('\\', '/')))
                    return new Error(ErrorCode.BAD_PARAMETER);
            }
            catch
            {
                return new Error(ErrorCode.BAD_PARAMETER);
            }

            return Error.None;
        }

        protected virtual bool DoesDirectoryExist(string filePath) => Directory.Exists(filePath);

        protected virtual bool DoesFileExist(string filePath) => File.Exists(filePath);

        protected virtual Error CreateDirectory(string filePath)
        {
            Error validPathError = IsValidPath(filePath);
            if (validPathError) return validPathError;
            
            string directoryPath = Path.GetDirectoryName(filePath);

            if (string.IsNullOrEmpty(directoryPath)) return new Error(ErrorCode.BAD_PARAMETER);

            try
            {
                Directory.CreateDirectory(directoryPath);
            }
            catch (Exception exception)
            {
                return new ErrorException(exception);
            }

            return Error.None;
        }

        protected virtual Error DeleteDirectoryAndContents(string filePath)
        {
            Error validPathError = IsValidPath(filePath);
            if (validPathError) return validPathError;
            
            if (!DoesDirectoryExist(filePath)) return Error.None;

            try
            {
                Directory.Delete(filePath, true);
            }
            catch (Exception exception)
            {
                return new ErrorException(exception);
            }

            return Error.None;
        }

        protected virtual Error DeleteFile(string filePath)
        {
            Error validPathError = IsValidPath(filePath);
            if (validPathError) return validPathError;
            
            if (!DoesFileExist(filePath)) return Error.None;

            try
            {
                File.Delete(filePath);
            }
            catch (Exception exception)
            {
                return new ErrorException(exception);
            }

            return Error.None;
        }

#region File Read/Write

        public virtual async Task<Error> WriteFile(string path, byte[] data, int bytesToWrite)
        {
            if (IsShuttingDown)
                return new Error(ErrorCode.SHUTTING_DOWN);
            
            Error validPathError = IsValidPath(path);
            if (validPathError) return validPathError;
            
            if (data == null) return new Error(ErrorCode.BAD_PARAMETER);
            
            // Doing this before we await in progress operations informs DataStorage to actually wait for all queued
            // operations to finish / cancel appropriately
            OngoingTaskCount++;
            
            if (ActiveFileHandlesDictionary.TryGetValue(path, out TaskCompletionSource<Error> task))
                await task.Task;

            var handleTcs = new TaskCompletionSource<Error>();
            
            ActiveFileHandlesDictionary[path] = handleTcs;

            Error error = Error.None;

            // Every exit must release the handle and decrement OngoingTaskCount, or Shutdown waits forever
            // and later reads/writes of this path block on the abandoned handle
            try
            {
                error = CreateDirectory(path);
                if (error) return error;

                await using FileStream fileStream = File.Open(path, FileMode.Create);
                fileStream.Position = 0;
                await fileStream.WriteAsync(data, 0, bytesToWrite, CancellationToken.None);
            }
            catch (Exception exception)
            {
                error = new ErrorException(exception);
            }
            finally
            {
                ActiveFileHandlesDictionary.Remove(path);
                handleTcs.TrySetResult(error);
                OngoingTaskCount--;
            }

            return error;
        }

        protected virtual async Task<(Error error, byte[] result)> ReadFile(string path)
        {
            if (IsShuttingDown)
                return (new Error(ErrorCode.SHUTTING_DOWN), null);
            
            byte[] output = Array.Empty<byte>();

            Error validPathError = IsValidPath(path);
            if (validPathError) return (validPathError, output);
            
            if (!DoesFileExist(path)) return (new Error(ErrorCode.FILE_NOT_FOUND), output);

            // Doing this before we await in progress operations informs DataStorage to actually wait for all queued
            // operations to finish / cancel appropriately
            OngoingTaskCount++;
            
            if (ActiveFileHandlesDictionary.TryGetValue(path, out TaskCompletionSource<Error> task))
                await task.Task;

            var handleTcs = new TaskCompletionSource<Error>();
            
            ActiveFileHandlesDictionary[path] = handleTcs;

            Error error = Error.None;
            
            try
            {
                await using FileStream fileStream = File.Open(path, FileMode.Open);
                output = new byte[fileStream.Length];
                _ = await fileStream.ReadAsync(output, 0, output.Length);
            }
            catch (Exception exception)
            {
                error = new ErrorException(exception);
            }
            finally
            {
                ActiveFileHandlesDictionary.Remove(path);
                handleTcs.TrySetResult(error);
                OngoingTaskCount--;
            }

            return (error, output);
        }

        protected virtual async Task<Error> WriteTextFile(string path, string data)
        {
            Error validPathError = IsValidPath(path);
            if (validPathError) return validPathError;
            
            if (string.IsNullOrEmpty(data)) return new Error(ErrorCode.BAD_PARAMETER);

            (Error error, byte[] result) = ConvertUTF8Data(data);

            if (error) return error;

            return await WriteFile(path, result, result.Length);
        }

        protected virtual async Task<(Error error, string result)> ReadTextFile(string path)
        {
            var output = string.Empty;

            if (ShutdownToken.IsCancellationRequested) return (new Error(ErrorCode.SHUTTING_DOWN), output);
            
            Error validPathError = IsValidPath(path);
            if (validPathError) return (validPathError, output);
            
            if (!DoesFileExist(path)) return (new Error(ErrorCode.FILE_NOT_FOUND), output);

            (Error error, byte[] data) = await ReadFile(path);
            if (!error) (error, output) = TryParseUTF8Data(data);

            return (error, output);
        }

#endregion

#region Encoding

        protected virtual (Error error, string result) TryParseUTF8Data(byte[] data)
        {
            if (data == null) return (new Error(ErrorCode.BAD_PARAMETER), string.Empty);

            try
            {
                string output = Encoding.UTF8.GetString(data);
                return (Error.None, output);
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception parsing bytes to string: {exception}");
                return (new ErrorException(exception), string.Empty);
            }
        }

        protected virtual (Error error, byte[] result) ConvertUTF8Data(string data)
        {
            if (string.IsNullOrEmpty(data)) return (new Error(ErrorCode.BAD_PARAMETER), Array.Empty<byte>());

            try
            {
                byte[] output = Encoding.UTF8.GetBytes(data);
                return (Error.None, output);
            }
            catch (Exception exception)
            {
                ModioLog.Error?.Log($"Exception parsing string to bytes: {exception}");
                return (new Error(ErrorCode.BAD_PARAMETER), Array.Empty<byte>());
            }
        }

#endregion

#region Paths

        public virtual string GetModfilePath(long modId, long modfileId)
            => Path.Combine(Root, "Modfiles", $"{modId}_{modfileId}_modfile.zip");

        public virtual string GetInstallPath(long modId, long modfileId)
            // Match V2 install path. Note that initial V3 versions put mods in an "Installed" directory; see MigrateLegacyModInstalls
            => $"{Path.Combine(Root, "mods", $"{modId}_{modfileId}")}{Path.DirectorySeparatorChar}";

        protected virtual string GetTemporaryInstallPath(long modId, long modfileId)
            => $"{Path.Combine(Root, "Temp", $"{modId}_{modfileId}")}{Path.DirectorySeparatorChar}";

        protected virtual string GetGameDataFilePath()
            => Path.Combine(Root, $"{GameId}_game_data.json");

        protected virtual string GetIndexFilePath() 
            => Path.Combine(Root, $"{GameId}_mod_index.json");

        protected virtual string GetUserDataFilePath(string localUserId)
            => Path.Combine(UserRoot, $"{localUserId}_user_data.json");

        protected virtual string GetImageDataFilePath(Uri serverPath)
            => Path.Combine(Root, $"ImageCache{serverPath.LocalPath}");

#endregion

        public virtual bool DoesModfileExist(long modId, long modfileId)
        {
            string filePath = GetModfilePath(modId, modfileId);
            return DoesFileExist(filePath);
        }

        public virtual bool DoesInstallExist(long modId, long modfileId)
        {
            string directoryPath = GetInstallPath(modId, modfileId);
            return DoesDirectoryExist(directoryPath);
        }

        public virtual async Task<Error> CompressToZip(string filePath, Stream outputTo)
        {
            if (!DoesDirectoryExist(filePath) && !DoesFileExist(filePath))
            {
                ModioLog.Error?.Log($"Unable to compress to zip: Directory doesn't exist: {filePath}");
                return new Error(ErrorCode.FILE_NOT_FOUND);
            }

            Error returnError = Error.None;

            // So the substring is reliable we get the full path here
            filePath = Path.GetFullPath(filePath);

            await using var zipStream = new ZipOutputStream(outputTo);

            foreach ((Error error, string fileName) in IterateFilesInDirectory(filePath))
            {
                if (error) continue;

                await using FileStream fileStream = File.Open(fileName, FileMode.Open);
                string entryName = Path.GetFullPath(fileName).Substring(filePath.Length);
                
                if (string.IsNullOrEmpty(entryName)) 
                    entryName = Path.GetFileName(filePath);

                await CompressStream(entryName, fileStream, zipStream);
            }

            return returnError;
        }

        public virtual async Task<(Error, Stream)> CompressToZipStream(string filePath, long modId)
        {
            string temporaryDirectoryPath = ModioClient.DataStorage.GetInstallPath(modId, 0);
            Directory.CreateDirectory(temporaryDirectoryPath);
            var temporaryFilePath = Path.Combine(temporaryDirectoryPath, "upload.zip");

            await using (Stream writerStream = File.Open(temporaryFilePath, FileMode.Create))
            {
                Error error = await ModioClient.DataStorage.CompressToZip(filePath, writerStream);

                if (error) 
                    return (error, null);
            }

            Stream readStream = File.Open(temporaryFilePath, FileMode.Open);

            return (Error.None, readStream);
        }

        public virtual Task CleanUpCompressToZipStream(long modId)
        {
            string temporaryDirectoryPath = ModioClient.DataStorage.GetInstallPath(modId, 0);
            string temporaryFilePath = Path.Combine(temporaryDirectoryPath, "upload.zip");
            File.Delete(temporaryFilePath);
            return Task.CompletedTask;
        }

        protected virtual async Task CompressStream(string entryName, Stream stream, ZipOutputStream zipStream)
        {
            var newEntry = new ZipEntry(entryName);

            zipStream.PutNextEntry(newEntry);

            //Use this if we don't need progress tracking, otherwise use the block below
            // (or just track stream.Position/stream.Length while waiting on this task)
            await stream.CopyToAsync(zipStream, 4096);

            /*
            byte[] data = new byte[4096];
            long max = stream.Length;
            stream.Position = 0;

            while(stream.Position < stream.Length)
            {
                int size = await stream.ReadAsync(data, 0, data.Length);

                if (size <= 0)
                    break;

                await zipStream.WriteAsync(data, 0, size);

                if(progressHandle != null)
                {
                    // This is only the progress for the current entry
                    progressHandle.Progress = stream.Position / (float)max;
                }
            }*/

            zipStream.CloseEntry();
        }

        protected virtual IEnumerable<(Error error, string fileName)> IterateFilesInDirectory(string directoryPath)
        {
            if (!DoesDirectoryExist(directoryPath))
            {
                if (DoesFileExist(directoryPath))
                    yield return (Error.None, directoryPath);
                else
                    yield return (new Error(ErrorCode.FILE_NOT_FOUND), null);

                yield break;
            }

            const string AllFilesFilter = "*";

            foreach (string file in Directory.EnumerateFiles(
                         directoryPath,
                         AllFilesFilter,
                         SearchOption.AllDirectories
                     ))
                yield return (Error.None, file);
        }

        protected virtual IEnumerable<(Error error, string directoryPath)> IterateDirectoriesInDirectory(
            string directoryPath
        )
        {
            if (!DoesDirectoryExist(directoryPath))
            {
                yield return (new Error(ErrorCode.FILE_NOT_FOUND), null);
                yield break;
            }

            foreach (string file in Directory.EnumerateDirectories(directoryPath)) yield return (Error.None, file);
        }
    }
}
