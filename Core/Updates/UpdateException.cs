using System;

namespace Vigie.Core.Updates
{
    /// <summary>Mise à jour impossible ou refusée. Le message s'adresse à l'utilisateur.</summary>
    public sealed class UpdateException : Exception
    {
        public UpdateException(string message) : base(message)
        {
        }

        public UpdateException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
