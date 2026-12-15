using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Modio.Errors
{
    /// <summary>
    /// An OAuth 2.0 error (RFC 6749 section 5.2), returned by <c>POST /oauth/token</c> in place of a mod.io error
    /// object. It means the server processed and rejected the grant, ie; a refresh token that is expired, revoked or
    /// already used.
    /// </summary>
    public class OAuthError : Error
    {
        /// <summary>The OAuth 2.0 error code, ie; <c>invalid_grant</c>.</summary>
        public readonly string OAuthErrorCode;

        readonly string _description;

        internal OAuthError(string oAuthErrorCode, string description)
            : base(ErrorCode.USER_NOT_AUTHENTICATED)
        {
            OAuthErrorCode = oAuthErrorCode;
            _description = description;
        }

        public override string GetMessage() => $"{base.GetMessage()}\n OAuth error: {OAuthErrorCode} - {_description}";

        /// <summary>mod.io error objects nest their details in an <c>error</c> object, OAuth errors use a string.</summary>
        internal static bool TryParse(string json, out OAuthError error)
        {
            error = null;

            JObject body;

            try
            {
                body = JObject.Parse(json);
            }
            catch (JsonException)
            {
                return false;
            }

            if (body["error"] is not JValue { Type: JTokenType.String, } code)
                return false;

            error = new OAuthError((string)code, (string)body["error_description"]);
            return true;
        }
    }
}
