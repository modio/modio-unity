using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Modio.API;
using Modio.API.HttpClient;
using Modio.API.Interfaces;
using UnityEngine.Networking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Modio.API.SchemaDefinitions;
using Modio.Authentication;
using Modio.Errors;
using Modio.Extensions;
using Modio.Users;

namespace Modio.Unity
{
    public class ModioAPIUnityClient : IModioAPIInterface
    {
        const long UNAUTHORIZED_RESPONSE = 401;
        
        string _basePath = string.Empty;
        readonly List<string> _defaultParameters = new List<string>();
        readonly Dictionary<string, string> _pathParameters = new Dictionary<string, string>();
        readonly Dictionary<string, string> _defaultHeaders = new Dictionary<string, string>();
        readonly List<UnityWebRequest> _webRequests = new List<UnityWebRequest>();
        
        CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        static Task<Error> _reauthTask;
        DateTime _timeOfLastReauthentication;

        public void SetBasePath(string value) => _basePath = value;

        public void SetUserAgent(string value)
        {
            _defaultHeaders["User-Agent"] = value;
        }

        public void AddDefaultPathParameter(string key, string value) => _pathParameters[key] = value;

        public void RemoveDefaultPathParameter(string key) => _pathParameters.Remove(key);

        public void AddDefaultParameter(string value) => _defaultParameters.Add(value);

        public void RemoveDefaultParameter(string value) => _defaultParameters.Remove(value);
        
        public void ResetConfiguration()
        {
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource = new CancellationTokenSource();
            
            _defaultParameters.Clear();
            _pathParameters.Clear();
            _defaultHeaders.Clear();
            _basePath = string.Empty;
            _timeOfLastReauthentication = DateTime.MinValue;
            
            ModioClient.OnShutdown -= Shutdown;
            ModioClient.OnShutdown += Shutdown;
        }
        
        void Shutdown()
        {
            _cancellationTokenSource?.Cancel();
        }

        public async Task<(Error, Stream)> DownloadFile(string url, CancellationToken token = default, bool allowReauth = true)
        {
            (Error testError, var fakeUnityApiResponse) = await CheckFakeErrorsForTest(url);

            if (testError)
                return (testError, null);
            
            if (string.IsNullOrEmpty(url))
            {
                ModioLog.Error?.Log($"Attempting to download null url");
                return (new HttpError(HttpErrorCode.REQUEST_ERROR), null);
            }

            var downloadRequest = ModioAPIRequest.New(url);
            CancellationToken cachedShutdownToken = _cancellationTokenSource?.Token ?? CancellationToken.None;
            if (token == default(CancellationToken))
                token = cachedShutdownToken;
            
            var handler = new StreamingDownloadHandler(1024 * 1024, token);
            UnityWebRequest webRequest = CreateWebRequest(downloadRequest, url, handler);
            
            handler.SetCallingRequest(webRequest);
            webRequest.disposeDownloadHandlerOnDispose = true;
            TrackRequest(webRequest);
            
            Error error = await EnforceAuthentication(downloadRequest, webRequest);

            if (error)
                return (error, null);

            string sentAuthToken = GetSentAuthToken(webRequest);

            await LogRequest(webRequest);
            Stream stream;
            UnityWebRequestAsyncOperation requestAsyncOperation = null;
            // NOTE: Downloads aren't rate limited, so we don't check for them here
            try
            {
                //webRequest.responseCode is -1;
                if(fakeUnityApiResponse == null)
                {
                    requestAsyncOperation = webRequest.SendWebRequest();
                    requestAsyncOperation.completed += handler.DownloadCompleted;
                    await handler.ResponseReceived();
                }
                if (token.IsCancellationRequested
                    || cachedShutdownToken.IsCancellationRequested
                    || (fakeUnityApiResponse == null && WasAborted(webRequest)))
                    throw new TaskCanceledException();

                long responseCode = fakeUnityApiResponse?.ResponseCode ?? webRequest.responseCode;

                //This is an unusual case that happens on certain platforms
                if (responseCode == 0)
                    responseCode = await GetResponseCodeFromHeadRequest(responseCode);

                if (responseCode is < 200 or >= 300)
                {
                    if (!IsResponseConnectionFailure(responseCode))
                    {
                        Stream jsonResponseStream;

                        if (fakeUnityApiResponse != null)
                            jsonResponseStream = new MemoryStream(Encoding.Default.GetBytes(fakeUnityApiResponse.JsonResponse));
                        else
                        {
                            await handler.WaitForComplete();
                            jsonResponseStream = handler.GetStream();
                        }
                        var streamReader = new StreamReader(jsonResponseStream);
                        error = await GetErrorAndLogBadResponse(responseCode, streamReader);
                        
                        if (allowReauth && error.Code == ErrorCode.EXPIRED_OR_REVOKED_ACCESS_TOKEN)
                            return await ReauthenticateWithResponse(
                                () => DownloadFile(url, token, false),
                                sentAuthToken
                            );
                        
                        return (error, null);
                    }
                    
                    ModioLog.Error?.Log($"Unable to reach mod.io servers {webRequest.responseCode} [{webRequest.result}] {webRequest.error}");
                    ModioAPI.SetOfflineStatus(true);
                    
                    await WaitToDispose(webRequest, handler);

                    return (new Error(ErrorCode.CANNOT_OPEN_CONNECTION), null);
                }

                stream = handler.GetStream();
            }
            catch (TaskCanceledException)
            {
                ModioLog.Verbose?.Log($"Cancelled downloading file: {url}");

                // A faked response never sends the request, so it never completes and WaitToDispose would hang
                if (fakeUnityApiResponse != null)
                {
                    UntrackRequest(webRequest);
                    webRequest.Dispose();
                }
                else
                {
                    webRequest.Abort();
                    await WaitToDispose(webRequest, handler);
                }

                if (cachedShutdownToken.IsCancellationRequested)
                    return (new Error(ErrorCode.SHUTTING_DOWN), null);
                return (new Error(ErrorCode.OPERATION_CANCELLED), null);
            }
            catch (Exception e)
            {
                ModioLog.Error?.Log($"Exception in {url}: {e}");

                webRequest.Abort();

                await WaitToDispose(webRequest, handler);

                return (new ErrorException(e), null);
                
            }
            
            //dispose the web request when the operation is completed
            if (requestAsyncOperation != null)
                requestAsyncOperation.completed += (_) =>
                {
                    UntrackRequest(webRequest);
                    webRequest.Dispose();
                };
            else
            {
                UntrackRequest(webRequest);
                webRequest.Dispose();
            }

            return (Error.None, stream);

            async Task<long> GetResponseCodeFromHeadRequest(long responseCode)
            {
                using UnityWebRequest headRequest = CreateWebRequest(downloadRequest, url, new DownloadHandlerBuffer(), true);
                error = await EnforceAuthentication(downloadRequest, headRequest);
                
                if (error)
                    return responseCode;
                    
                headRequest.SendWebRequest();
                
                while (!headRequest.isDone)
                    await Task.Delay(30, cachedShutdownToken);

                responseCode = headRequest.responseCode;
                return responseCode;
            }
        }

        async Task WaitToDispose(UnityWebRequest webRequest, StreamingDownloadHandler handler = null)
        {
            // Detach up front so a late 'completed' callback can't touch the request once we start
            // tearing it down (DisposeWayLater disposes on a delay, decoupled from this method).
            handler?.DetachRequest();
            
            while (!webRequest.isDone)
                await Task.Delay(30);
            UntrackRequest(webRequest);
        
            DisposeWayLater(webRequest).ForgetTaskSafely();
        }

        /// <param name="rejectedAuthToken">The access token the rejected request was sent with.</param>
        async Task<(Error, T)> ReauthenticateWithResponse<T>(Func<Task<(Error,T)>> callback, string rejectedAuthToken)
        {

            Error error = Error.None;
            if (!User.Current.IsAuthenticated)
            {
                ModioLog.Message?.Log("Not re-authenticating because user was never authenticated");
                return (new Error(ErrorCode.USER_NOT_AUTHENTICATED), default(T));
            }

            ModioLog.Message?.Log("Re-authenticating due to 401 Unauthorized response");
            // If we have a reauth task that is still running, we wait for it to complete
            if(_reauthTask is { IsCompleted: false, })
                error = await _reauthTask;
            // If we don't have a reauth task, we create one
            else if (ModioServices.Resolve<IModioAuthService>() is { } authService)
            {
                // Email can't re-authenticate without the user entering a new code, so we refresh the session instead
                if(authService is IPotentialModioEmailAuthService {IsEmailPlatform:true,})
                    _reauthTask = User.Current.RefreshAuthentication(rejectedAuthToken);
                // If we have attempted to auth within the last 3 seconds, we return an error
                else if ((DateTime.Now - _timeOfLastReauthentication).TotalSeconds < 3)
                {
                    ModioLog.Verbose?.Log("Attempting to re-authenticate too quickly, returning error");
                    return (new Error(ErrorCode.USER_NOT_AUTHENTICATED), default(T));
                }
                else
                {
                    _reauthTask = authService.Authenticate(false, null, false);
                    _timeOfLastReauthentication = DateTime.Now;
                }

                error = await _reauthTask;
            }

            if(error)
                return (error, default(T));
            
            return await callback();
        }

        /// <summary>
        /// We were seeing crashes in rare cases on some platforms when disposing webRequests too soon
        /// hack: delay an arbitrary second
        /// </summary>
        async Task DisposeWayLater(UnityWebRequest webRequest)
        {
            await Task.Delay(1000); // 1 second of hope
            webRequest?.Dispose();
        }

        Task<(Error, ModioAPITestSettings.FakeUnityApiResponse)> CheckFakeErrorsForTest(string url)
        {
            var testSettings = ModioClient.Settings.GetPlatformSettings<ModioAPITestSettings>();
            
            if(testSettings == null)
                return Task.FromResult((Error.None, default(ModioAPITestSettings.FakeUnityApiResponse)));

            if (testSettings.ShouldFakeDisconnected(url))
                return FakeConnectionError();

            if (testSettings.ShouldFakeRateLimit(url))
                return Task.FromResult<(Error, ModioAPITestSettings.FakeUnityApiResponse)>(
                    (new RateLimitError(RateLimitErrorCode.RATELIMITED, 42), null));

            if (testSettings.ShouldFakeExpiredToken(url))
                return Task.FromResult<(Error, ModioAPITestSettings.FakeUnityApiResponse)>(
                    (new Error(ErrorCode.EXPIRED_OR_REVOKED_ACCESS_TOKEN), null)
                );
            
            return Task.FromResult((Error.None, testSettings.GetFakeUnityResponse(url)));

            async Task<(Error,ModioAPITestSettings.FakeUnityApiResponse)> FakeConnectionError()
            {
                await Task.Delay((int)(testSettings.FakeDisconnectedTimeoutDuration * 1000));
            
                return (new Error(ErrorCode.CANNOT_OPEN_CONNECTION), null);
            }
        }

        public void SetDefaultHeader(string name, string value) => _defaultHeaders[name] = value;

        public void RemoveDefaultHeader(string name) => _defaultHeaders.Remove(name);
        
        UnityWebRequest CreateWebRequest(ModioAPIRequest request, string target,DownloadHandler downloadHandler = null, bool headMethod = false)
        {
            var webRequest = new UnityWebRequest(target, headMethod? UnityWebRequest.kHttpVerbHEAD : MapMethod(request.Method))
            {
                downloadHandler = downloadHandler ?? new DownloadHandlerBuffer(),
            };

            foreach (KeyValuePair<string, string> header in _defaultHeaders)
            {
                webRequest.SetRequestHeader(header.Key, header.Value);
            }
            
            webRequest.SetRequestHeader("User-Agent", $"{Version.GetCurrent()}");
            webRequest.uploadHandler = MapUploadHandler(request);

            if (webRequest.uploadHandler == null)
                webRequest.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");

            foreach (KeyValuePair<string, string> headerParameter in request.Options.HeaderParameters)
            {
                webRequest.SetRequestHeader(headerParameter.Key, headerParameter.Value);
            }
            
            foreach (KeyValuePair<string, string> header in _defaultHeaders)
            {
                request.Options.HeaderParameters[header.Key] = header.Value;
            }

            return webRequest;
        }
        
        static async Task<Error> EnforceAuthentication(ModioAPIRequest downloadRequest, UnityWebRequest webRequest)
        {
            Error error = Error.None;
            
            // If we don't need authentication, we skip all this
            if (!downloadRequest.Options.RequiresAuthentication)
            {
                webRequest.SetRequestHeader("Authorization", $"Bearer {User.Current?.GetAuthToken()}");
                
                return Error.None;
            }
            
            // If we need authentication but the user isn't authenticated, we return an error
            // ie; never authenticated
            if (!User.Current.IsAuthenticated)
                return new Error(ErrorCode.USER_NOT_AUTHENTICATED);
            
            // If we have a reauth task that is still running, we wait for it to complete
            if(_reauthTask is {IsCompleted:false,})
                error = await _reauthTask;
            
            webRequest.SetRequestHeader("Authorization", $"Bearer {User.Current?.GetAuthToken()}");

            return error;
        }

        static string GetSentAuthToken(UnityWebRequest webRequest)
        {
            const string bearerPrefix = "Bearer ";
            string header = webRequest.GetRequestHeader("Authorization");

            return header != null && header.StartsWith(bearerPrefix, StringComparison.Ordinal)
                ? header.Substring(bearerPrefix.Length)
                : header;
        }

        async Task<(Error error, T)> GetJson<T>(ModioAPIRequest request, Func<JsonTextReader, Task<T>> reader, bool allowReauth = true)
        {
            string target = BuildPath(request);


            (Error error, ModioAPITestSettings.FakeUnityApiResponse fakeResponse) = await CheckFakeErrorsForTest(target);
            if(error)
                return (error, default(T));
            
            using UnityWebRequest webRequest = CreateWebRequest(request, target);

            error = await EnforceAuthentication(request, webRequest);
            if (request.Options.RequiresAuthentication)
            {
                if(_reauthTask is {IsCompleted:false,})
                    error = await _reauthTask;
                else if (!User.Current.IsAuthenticated)
                    return (new Error(ErrorCode.USER_NOT_AUTHENTICATED), default(T));
                    
            }
            if (error)
                return (error, default(T));

            string sentAuthToken = GetSentAuthToken(webRequest);

            TrackRequest(webRequest);

            CancellationToken cachedShutdownToken = _cancellationTokenSource?.Token ?? CancellationToken.None;

            try
            {
                await LogRequest(webRequest, request);
                
                if(fakeResponse == null)
                    error = await SendRequest(webRequest, cachedShutdownToken);

                if (error)
                    return (error, default(T));

                string jsonResponse = fakeResponse?.JsonResponse ?? webRequest.downloadHandler.text;

                long responseCode = fakeResponse?.ResponseCode ?? webRequest.responseCode;

                // Error responses never hold credentials, and are what's needed to debug a failed login
                ModioLog.Verbose?.Log(
                    $"Response from {target}:\n"
                    + (request.Options.ContainsCredentials && responseCode is >= 200 and < 300
                        ? ModioAPIRequestOptions.CREDENTIALS_OMITTED
                        : jsonResponse)
                );

                if (responseCode == 204)
                    return (Error.None, (T)(object)new Response204());

                if (responseCode is < 200 or >= 300)
                {
                    if (IsResponseConnectionFailure(responseCode))
                    {
                        ModioLog.Error?.Log($"Unable to reach mod.io servers {responseCode} [{webRequest.result}] {webRequest.error}");
                        ModioAPI.SetOfflineStatus(true);
                        return (new Error(ErrorCode.CANNOT_OPEN_CONNECTION), default(T));
                    }

                    string rayId;
                    
                    if (responseCode != 429
                        || !(fakeResponse?.ResponseHeaders ?? webRequest.GetResponseHeaders()).TryGetValue("retry-after", out string retryHeader)
                        || string.IsNullOrEmpty(retryHeader)
                        || !int.TryParse(retryHeader, out int retryAfterSeconds))
                    {
                        error = GetErrorAndLogBadResponse(responseCode, jsonResponse);

                        if (fakeResponse == null
                            && webRequest.GetResponseHeaders().TryGetValue("CF-RAY", out rayId))
                            error.AddCloudflareRayId(rayId);
                        
                        if (allowReauth && error.Code == ErrorCode.EXPIRED_OR_REVOKED_ACCESS_TOKEN)
                            return await ReauthenticateWithResponse(
                                () => GetJson(request, reader, false),
                                sentAuthToken
                            );

                        return (error, default(T));
                    }
                    
                    GetErrorAndLogBadResponse(responseCode, jsonResponse);
                    return (new RateLimitError(RateLimitErrorCode.RATELIMITED, retryAfterSeconds), default(T));
                }

                if (ModioAPI.IsOffline)
                    ModioAPI.SetOfflineStatus(false);

                using var stringReader = new StringReader(jsonResponse);
                using var jsonTextReader = new JsonTextReader(stringReader);
                return (Error.None, await reader(jsonTextReader));
            }
            catch (JsonException e)
            {
                ModioLog.Verbose?.Log(ErrorCode.HTTP_EXCEPTION.GetMessage($"{target}\n{e}"));
                return (new Error(ErrorCode.INVALID_JSON), default(T));
            }
            catch (Exception e)
            {
                ModioLog.Error?.Log(e);
                return (new Error(ErrorCode.INVALID_JSON), default(T));
            }
            finally
            {
                UntrackRequest(webRequest);
            }
        }

        static async Task<Error> GetErrorAndLogBadResponse(long httpResponseCode, StreamReader streamReader)
        {
            TextReader overrideStream = null;

            // It's possible (though hopefully rare) for the server to return a different error before our JSON ErrorObject
            if (streamReader.Peek() != '{')
            {
                string errorResponse = await streamReader.ReadToEndAsync();

                int firstOpenBracketIndex = errorResponse.IndexOf('{');

                if (firstOpenBracketIndex > 0)
                {
                    string serverError = errorResponse.Substring(0, firstOpenBracketIndex);
                    ModioLog.Warning?.Log($"HTTP Code: [{httpResponseCode}] Unexpected error from server before JSON: {serverError}");
                    errorResponse = errorResponse.Substring(firstOpenBracketIndex);
                }
                else if (firstOpenBracketIndex == -1)
                {
                    if (errorResponse == "File Not Found") return new Error(ErrorCode.FILE_NOT_FOUND);

                    ModioLog.Warning?.Log($"HTTP Code: [{httpResponseCode}] Unexpected error from server instead of JSON: {errorResponse}");
                    return new Error(ErrorCode.INVALID_JSON);
                }

                overrideStream = new StringReader(errorResponse);
            }

            ErrorObject errorToken;

            try
            {
                using var jsonErrorTextReader = new JsonTextReader(overrideStream ?? streamReader);
                errorToken = new JsonSerializer().Deserialize<ErrorObject>(jsonErrorTextReader);
            }
            catch (JsonException e)
            {
                ModioLog.Error?.Log($"HTTP Code: [{httpResponseCode}] There is an error with the json response: {e}");
                return new ErrorException(e, ErrorCode.INVALID_JSON);
            }

            if (errorToken.Error.ErrorRef == 0)
            {
                ModioLog.Error?.Log(
                    $"HTTP Code: [{httpResponseCode}] Invalid error returned from API, please contact mod.io support.\n"
                    + $"{errorToken.Error.Code}: {errorToken.Error.Message}"
                );

                return new ErrorEmbedded(ErrorCode.UNKNOWN,errorToken.Error);
            }

            overrideStream?.Dispose();
            return new ErrorEmbedded(errorToken.Error);
        }
        
        static Error GetErrorAndLogBadResponse(long httpResponseCode, string jsonResponse)
        {
            if (string.IsNullOrEmpty(jsonResponse))
            {
                ModioLog.Error?.Log($"HTTP Code: [{httpResponseCode}] Empty json response received. An unknown error has occured.");
                return new Error(ErrorCode.INVALID_JSON);
            }
            
            // It's possible (though hopefully rare) for the server to return a different error before our JSON ErrorObject
            if (!string.IsNullOrEmpty(jsonResponse) && jsonResponse[0] != '{')
            {
                int firstOpenBracketIndex = jsonResponse.IndexOf('{');

                if (firstOpenBracketIndex > 0)
                {
                    string serverError = jsonResponse.Substring(0, firstOpenBracketIndex);
                    ModioLog.Warning?.Log($"HTTP Code: [{httpResponseCode}] Unexpected error from server before JSON: {serverError}");
                    jsonResponse = jsonResponse.Substring(firstOpenBracketIndex);
                }
                else
                {
                    if (jsonResponse == "File Not Found") return new Error(ErrorCode.FILE_NOT_FOUND);

                    ModioLog.Error?.Log($"HTTP Code: [{httpResponseCode}] Unexpected error from server instead of JSON: {jsonResponse}");
                    return new Error(ErrorCode.INVALID_JSON);
                }
            }

            ErrorObject errorToken;
            try {
                using var sr = new StringReader(jsonResponse);
                using var jsonErrorTextReader = new JsonTextReader(sr);
                errorToken = new JsonSerializer().Deserialize<ErrorObject>(jsonErrorTextReader);
            }
            catch (JsonException) when (OAuthError.TryParse(jsonResponse, out OAuthError oAuthError))
            {
                return oAuthError;
            }
            catch (JsonException e)
            {
                ModioLog.Error?.Log($"HTTP Code: [{httpResponseCode}] There is an error with the json response: {e}");
                ModioLog.Verbose?.Log($"Errored JSON Response: {jsonResponse}");
                return new ErrorException(e, ErrorCode.INVALID_JSON);
            }
            
            if (errorToken.Error.ErrorRef == 0)
            {
                ModioLog.Error?.Log(
                    $"HTTP Code: [{httpResponseCode}] Invalid error returned from API, please contact mod.io support.\n"
                    + $"{errorToken.Error.Code}: {errorToken.Error.Message}"
                );
                return new ErrorEmbedded(ErrorCode.UNKNOWN,errorToken.Error);

            }

            return new ErrorEmbedded(errorToken.Error);
        }

        public Task<(Error error, T? result)> GetJson<T>(ModioAPIRequest request, bool allowReauth = true) where T : struct
        {
            return GetJson(request, reader => Task.FromResult((T?)new JsonSerializer().Deserialize<T>(reader)), allowReauth);
        }
        
        public Task<(Error error, JToken)> GetJson(ModioAPIRequest request, bool allowReauth = true)
        {
            return GetJson(request, reader => JToken.ReadFromAsync(reader), allowReauth);
        }


        private UploadHandler MapUploadHandler(ModioAPIRequest request)
        {
            switch (request.ContentType)
            {
                case ModioAPIRequestContentType.None: return null;

                case ModioAPIRequestContentType.FormUrlEncoded:
                    string formData = CreateFormUrlEncodedContent(request.Options.FormParameters);

                    if (!string.IsNullOrEmpty(formData))
                    {
                        return new UploadHandlerRaw(Encoding.UTF8.GetBytes(formData))
                        {
                            contentType = "application/x-www-form-urlencoded",
                        };
                    }

                    return null;

                case ModioAPIRequestContentType.MultipartFormData:
                    return CreateMultipartFormDataUploadHandler(request.Options);

                case ModioAPIRequestContentType.ByteArray: return PrepareByteArray(request.Options);

                case ModioAPIRequestContentType.String
                    when request.ContentTypeHint == "application/json":
                    return new UploadHandlerRaw(request.Options.BodyDataBytes)
                    {
                        contentType = request.ContentTypeHint,
                    };

                case ModioAPIRequestContentType.Multipart:
                case ModioAPIRequestContentType.Stream:

                default:
                    throw new NotSupportedException($"{nameof(ModioAPIRequestContentType)} value of {request.ContentType} is not supported.");
            }
        }

        private UploadHandler CreateMultipartFormDataUploadHandler(ModioAPIRequestOptions options)
        {
            string boundary = Guid.NewGuid().ToString().ToUpperInvariant();
            byte[] bytes = CreateMultipartFormDataByteArray(options, boundary);

            var uploadHandler = new UploadHandlerRaw(bytes)
            {
                contentType = "multipart/form-data; boundary=" + boundary,
            };

            return uploadHandler;
        }

        internal static byte[] CreateMultipartFormDataByteArray(ModioAPIRequestOptions options, string boundary)
        {
            using var formData = new MemoryStream();

            using (var writer = new StreamWriter(formData, new UTF8Encoding(false), 1024, true)) // Keeping stream open
            {
                writer.NewLine = "\r\n";
                
                foreach (KeyValuePair<string, string> formParameter in options.FormParameters)
                {
                    writer.WriteLine($"--{boundary}");
                    writer.WriteLine($"Content-Disposition: form-data; name={formParameter.Key}");
                    writer.WriteLine("Content-Type: text/plain; charset=utf-8");
                    writer.WriteLine(); // End of header
                    writer.WriteLine(formParameter.Value);
                }

                foreach (KeyValuePair<string, ModioAPIFileParameter> fileParameter in options.FileParameters)
                {
                    if (fileParameter.Value.Unused) continue;

                    using Stream stream = fileParameter.Value.GetContent();
                    if (stream == null) continue;

                    writer.WriteLine($"--{boundary}");

                    writer.WriteLine(
                        $"Content-Disposition: form-data; name=\"{fileParameter.Key}\"; filename=\"{fileParameter.Value.Name}\"; filename*=utf-8''{fileParameter.Value.Name}"
                    );

                    writer.WriteLine($"Content-Type: {fileParameter.Value.ContentType}");
                    writer.WriteLine(); // End of header
                    writer.Flush();     // Ensure header is written before the file content

                    stream.CopyTo(formData); // Directly copy the stream to avoid corruption

                    writer.WriteLine(); // Newline after file content
                }

                writer.WriteLine($"--{boundary}--"); // Final boundary marker
                writer.Flush();
            }

            byte[] bytes = formData.ToArray();
            return bytes;
        }

        static UploadHandler PrepareByteArray(ModioAPIRequestOptions options)
        {
            string boundary = Guid.NewGuid().ToString().ToUpperInvariant();

            return new UploadHandlerRaw(options.BodyDataBytes)
            {
                contentType = "multipart/form-data; boundary=" + boundary,
            };
        }

        private string CreateFormUrlEncodedContent(Dictionary<string, string> formParameters)
        {
            var sb = new StringBuilder();

            foreach (KeyValuePair<string, string> parameter in formParameters)
            {
                if (sb.Length > 0)
                {
                    sb.Append("&");
                }

                sb.Append($"{UnityWebRequest.EscapeURL(parameter.Key)}={UnityWebRequest.EscapeURL(parameter.Value)}");
            }

            return sb.ToString();
        }

        private string MapMethod(ModioAPIRequestMethod method)
        {
            return method switch
            {
                ModioAPIRequestMethod.Post   => UnityWebRequest.kHttpVerbPOST,
                ModioAPIRequestMethod.Put    => UnityWebRequest.kHttpVerbPUT,
                ModioAPIRequestMethod.Get    => UnityWebRequest.kHttpVerbGET,
                ModioAPIRequestMethod.Delete => UnityWebRequest.kHttpVerbDELETE,
                _                            => throw new NotSupportedException($"{nameof(ModioAPIRequestMethod)} value of {method} is not supported."),
            };
        }

        private string BuildPath(ModioAPIRequest request)
        {
            var builder = new StringBuilder($"{_basePath}{request.GetUri(_defaultParameters)}");

            foreach (KeyValuePair<string, string> pathParameter in _pathParameters)
                builder.Replace($"{{{pathParameter.Key}}}", pathParameter.Value);

            return builder.ToString();
        }

        async Task<Error> SendRequest(UnityWebRequest webRequest, CancellationToken shutdownToken = default, CancellationToken token = default)
        {
            UnityWebRequestAsyncOperation operation = webRequest.SendWebRequest();

            while (!operation.isDone)
            {
                if (token.IsCancellationRequested || shutdownToken.IsCancellationRequested)
                {
                    webRequest.Abort();
                    break;
                }
                await Task.Yield();
            }
            
            if (shutdownToken.IsCancellationRequested)
                return new Error(ErrorCode.SHUTTING_DOWN);

            if (token.IsCancellationRequested)
                return new Error(ErrorCode.OPERATION_CANCELLED);

            return Error.None;
        }

        public void Dispose()
        {
            _cancellationTokenSource?.Cancel();

            UnityWebRequest[] inFlight;

            lock (_webRequests)
            {
                inFlight = _webRequests.ToArray();
                _webRequests.Clear();
            }

            // Just abort and let the owning Task handle the dispose
            foreach (UnityWebRequest webRequest in inFlight)
                webRequest?.Abort();
        }

        void TrackRequest(UnityWebRequest webRequest)
        {
            lock (_webRequests)
                _webRequests.Add(webRequest);
        }

        void UntrackRequest(UnityWebRequest webRequest)
        {
            lock (_webRequests)
                _webRequests.Remove(webRequest);
        }

        Task LogRequest(UnityWebRequest request, ModioAPIRequest modioRequest = null)
        {

            if (ModioLog.Verbose == null){return Task.CompletedTask;}

            if (request == null)
                return Task.CompletedTask;

            var builder = new StringBuilder();
            builder.AppendLine($"{request.method} {request.uri.PathAndQuery} HTTP/1.1");

            if (modioRequest != null)
            {
                foreach ((string key, string value) in modioRequest.Options.HeaderParameters)
                {
                    builder.AppendLine(
                        string.Equals(key, "Authorization")
                            ? $"{key}: Bearer (omitted)"
                            : $"{key}: {string.Join(", ", value)}"
                        );
                }
            }
            
            foreach (var clientDefaultRequestHeader in _defaultParameters)
            {
                builder.AppendLine(clientDefaultRequestHeader);
            }
            
            if (request.uploadHandler != null && request.uploadHandler.data.Length != 0)
            {
                builder.AppendLine($"Content-Type: {request.uploadHandler.contentType}");
                builder.AppendLine();

                if (modioRequest?.Options.ContainsCredentials == true)
                    builder.Append(modioRequest.Options.DescribeCredentialBody());
                else if (modioRequest?.Options.FileParameters.Count > 0)
                {
                    using var stream = new MemoryStream(request.uploadHandler.data);
                    using var streamReader = new StreamReader(stream, new UTF8Encoding(false));
                    
                    string logOutput;
                    while ((logOutput = streamReader.ReadLine()) != string.Empty)
                    {
                        if (string.IsNullOrEmpty(logOutput)
                            || logOutput.Contains(".zip")
                            || logOutput.Contains(".png")
                            || logOutput.Contains(".jpg"))
                        {
                            builder.AppendLine($"Omitting file data content of type: {logOutput}");
                            break;
                        }

                        builder.AppendLine(logOutput);
                    }
                }
                else
                    builder.Append(Encoding.UTF8.GetString(request.uploadHandler.data));
            }
            ModioLog.Verbose?.Log(builder.ToString());

            return Task.CompletedTask;
        }

        const string REQUEST_ABORTED_ERROR = "Request aborted";

        static bool WasAborted(UnityWebRequest webRequest)
            => webRequest.result == UnityWebRequest.Result.ConnectionError
               && string.Equals(webRequest.error, REQUEST_ABORTED_ERROR, StringComparison.Ordinal);

        static bool IsResponseConnectionFailure(long responseCode)
            => responseCode <= 0       // Generic can't reach server
               || responseCode == 408  // Request timeout
               || responseCode == 503; // Server unavailable;
        
#region Debug Tools
        
        [ModioDebugMenu(ShowInSettingsMenu = true, ShowInBrowserMenu = false)]
        public static bool UseUnityClient
        {
            get => ModioServices.Resolve<IModioAPIInterface>() is ModioAPIUnityClient;
            set
            {
                if (value == UseUnityClient)// No change
                    return;

                if (value)
                    ModioServices.Bind<IModioAPIInterface>().FromNew<ModioAPIUnityClient>();
                else
                    ModioServices.Bind<IModioAPIInterface>().FromNew<ModioAPIHttpClient>();

                User.LogOut().ForgetTaskSafely();
            }
        }
#endregion
    }
}
