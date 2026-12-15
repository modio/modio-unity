using Newtonsoft.Json;

namespace Modio.API.SchemaDefinitions
{
    /// <summary>Response from exchanging a refresh token at <c>POST /oauth/token</c>.</summary>
    [JsonObject]
    internal readonly partial struct OAuthTokenObject
    {
        /// <summary>Token type, always Bearer.</summary>
        internal readonly string TokenType;
        /// <summary>Seconds until the supplied access token expires. Kept as a string, as the docs show it either way, and
        /// a parse failure here would lose a token pair the server has already rotated.</summary>
        internal readonly string ExpiresIn;
        /// <summary>The user's access token.</summary>
        internal readonly string AccessToken;
        /// <summary>A new refresh token that replaces the one exchanged. Refresh tokens are single-use, so this must be
        /// stored for the next refresh.</summary>
        internal readonly string RefreshToken;

        [JsonConstructor]
        public OAuthTokenObject(
            string token_type,
            string expires_in,
            string access_token,
            string refresh_token
        ) {
            TokenType = token_type;
            ExpiresIn = expires_in;
            AccessToken = access_token;
            RefreshToken = refresh_token;
        }
    }
}
