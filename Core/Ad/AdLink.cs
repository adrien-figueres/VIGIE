using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace Vigie.Core.Ad
{
    /// <summary>
    /// La session Active Directory du mode Serveur AD, partagée entre l'accueil (l'arborescence) et la page Domaine :
    /// une seule connexion, une seule lecture de l'annuaire, et chaque page voit le même état.
    /// À utiliser depuis le fil UI : <see cref="Changed"/> y est levé.
    /// </summary>
    public static class AdLink
    {
        private static readonly IReadOnlyList<AdObject> None = new AdObject[0];
        private static Task _connecting;

        public static AdSession Session { get; private set; }
        public static IReadOnlyList<AdObject> Objects { get; private set; } = None;

        /// <summary>Monte à chaque publication : une page sait si ce qu'elle affiche est périmé.</summary>
        public static int Version { get; private set; }

        public static event Action Changed;

        /// <summary>Le poste appartient à un domaine : la session Windows suffit à s'y connecter.</summary>
        public static bool OnDomain
        {
            get
            {
                try
                {
                    return !string.IsNullOrEmpty(IPGlobalProperties.GetIPGlobalProperties().DomainName);
                }
                catch (NetworkInformationException)
                {
                    return false;
                }
            }
        }

        public static void Publish(AdSession session, IReadOnlyList<AdObject> objects)
        {
            Session = session;
            Objects = objects ?? None;
            Version++;
            Changed?.Invoke();
        }

        public static void Clear()
        {
            Session?.Dispose();
            Publish(null, None);
        }

        /// <summary>Ouvre une session, lit l'annuaire et publie. Une seule tentative à la fois.</summary>
        public static Task Connect(string server, string user, string password)
        {
            if (_connecting != null && !_connecting.IsCompleted)
            {
                return _connecting;
            }
            return _connecting = ConnectCore(server, user, password);
        }

        private static async Task ConnectCore(string server, string user, string password)
        {
            var session = await AdSession.Open(server, user, password);
            List<AdObject> objects;
            try
            {
                objects = await session.Objects();
            }
            catch
            {
                session.Dispose();
                throw;
            }
            if (Session != null && Session != session)
            {
                Session.Dispose();
            }
            Publish(session, objects);
            Journal.Note("Active Directory · connecté à " + session.Domain.DnsName, "Contrôleur " + session.Domain.Server + ", compte " + session.Account);
        }

        /// <summary>Relit l'annuaire avec la session en cours.</summary>
        public static async Task Reload()
        {
            var s = Session;
            if (s == null)
            {
                return;
            }
            var objects = await s.Objects();
            if (s == Session)
            {
                Publish(s, objects);
            }
        }
    }
}
