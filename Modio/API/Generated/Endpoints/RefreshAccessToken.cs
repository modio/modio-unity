using System.Threading.Tasks;
using Modio.API.SchemaDefinitions;
using Modio.Errors;

namespace Modio.API
{
    public static partial class ModioAPI
    {
        public static partial class Authentication
        {
            /// <summary>Exchange a refresh token for a new access token. Refresh tokens are single-use: a successful
            /// request revokes the refresh token sent (and the access token issued with it) and returns a new pair.
            /// Email-issued refresh tokens are first-party, so don't need a client_id or client_secret.</summary>
            /// <param name="body"></param>
            internal static async Task<(Error error, OAuthTokenObject? oAuthTokenObject)> RefreshAccessToken(
                RefreshAccessTokenRequest body
            ) {
                if (!IsInitialized()) return (new Error(ErrorCode.API_NOT_INITIALIZED), null);

                using var request = ModioAPIRequest.New($"/oauth/token", ModioAPIRequestMethod.Post, ModioAPIRequestContentType.FormUrlEncoded);

                request.Options.MarkContainsCredentials();

                request.Options.AddBody(body);

                // Re-authentication waits on this request, so it must never trigger re-authentication itself
                return await _apiInterface.GetJson<OAuthTokenObject>(request, false);
            }
        }
    }
}
