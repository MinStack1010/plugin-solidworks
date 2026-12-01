using System;

namespace PluginSynode.Synode
{
    /// <summary>Expected error with a user-facing message (settings, network, upload, invalid GLB...).</summary>
    public class SynodeException : Exception
    {
        public SynodeException(string message) : base(message)
        {
        }

        public SynodeException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    /// <summary>The user is not (or no longer) logged in to Synode: logging in again may fix it.</summary>
    public sealed class AuthException : SynodeException
    {
        public AuthException(string message) : base(message)
        {
        }
    }
}
