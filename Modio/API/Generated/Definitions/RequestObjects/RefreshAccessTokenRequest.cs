using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Modio.API.SchemaDefinitions
{
    [JsonObject(NamingStrategyType = typeof(SnakeCaseNamingStrategy))]
    internal readonly partial struct RefreshAccessTokenRequest : IApiRequest
    {
        static readonly Dictionary<string, object> _bodyParameters = new Dictionary<string, object>();

        /// <summary>The refresh token which was returned previously with the access token.</summary>
        internal readonly string RefreshToken;

        public RefreshAccessTokenRequest(string refreshToken) => RefreshToken = refreshToken;

        public IReadOnlyDictionary<string, object> GetBodyParameters()
        {
            _bodyParameters.Clear();

            _bodyParameters.Add("grant_type", "refresh_token");
            _bodyParameters.Add("refresh_token", RefreshToken);

            return _bodyParameters;
        }
    }
}
