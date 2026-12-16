using System;

namespace Modio.Users
{
    internal class Authentication
    {
        internal string OAuthToken;
        /// <summary>Only issued by email authentication. Single-use, so replaced on every refresh.</summary>
        internal string RefreshToken;

    }
}
