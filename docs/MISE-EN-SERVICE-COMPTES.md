# Comptes et licences de Vigie

L'API du site raxolyth.com gère les comptes et signe les licences, PayPal encaisse l'achat de Pro (19,99 €) ou d'AD Windows Hosting (29,99 €, ou 10 € pour un détenteur de Pro), payés une fois, sans abonnement. Son adresse et sa clé publique sont dans `Core\Licensing\LicenseConfig.cs`.

## Compiler

| Commande | Résultat |
| --- | --- |
| `publish.ps1` | `dist\Vigie.exe`, avec le choix du serveur et la clé de dev. À ne jamais distribuer. |
| `publish.ps1 -Public` | `dist\Vigie.exe`, sans ce choix ni cette clé. La seule version à distribuer. |

Les deux écrivent le même fichier : relancer `publish.ps1 -Public` juste avant de distribuer. Fermer Vigie avant de compiler.

## Architecture

Le code serveur vit dans le dépôt du site, `Symfony-Carcassonne`, et n'a accès qu'à ses tables `vigie_*`.

| Élément | Rôle |
| --- | --- |
| `src/ApiResource/Vigie/`, `src/State/Vigie/` | Routes de l'API, sous `/vigie/v1`, sur l'hôte `api.raxolyth.com` seulement |
| `src/Vigie/` | Sessions, licences, signature, PayPal, e-mails, limites de débit |
| `src/Entity/Vigie/`, `migrations/` | Tables `vigie_user`, `vigie_session`, `vigie_license`, `vigie_device` |
| `src/Controller/Vigie/AccountPagesController.php` | Pages web sous `/vigie/compte/`, même hôte : confirmation, nouveau mot de passe, retour de PayPal |

| Route | Rôle |
| --- | --- |
| `POST auth/signup`, `login`, `refresh`, `recover`, `logout` | Compte et session |
| `POST license` | Délivre le jeton signé d'un appareil, libère une place |
| `GET devices` | Appareils du compte |
| `POST billing` | Ouvre l'achat de Pro (`action: buy`) |
| `POST paypal/webhook` | Règle une commande payée, retire Pro après un remboursement |

## Test en local

Tout tourne dans le Docker de dev, sans toucher à la production.

1. Lancer `docker compose up -d` dans le projet du site, puis `publish.ps1` dans Vigie.
2. Ouvrir `dist\Vigie.exe`. Son serveur, Production ou Local, se choisit dans la page Compte et reste affiché dans la barre du haut. Chaque serveur garde sa session.
3. Local signe avec la clé de dev de `app/.env.local`, jamais avec celle de production : sa moitié publique est dans `LicenseConfig.cs`. Si `vigie:license-key` la remplace, mettre à jour les deux.
4. Sur Local, créer un compte dans Vigie. L'e-mail de confirmation arrive dans Mailpit, sur http://localhost:8025. Aucun e-mail ne sort réellement.
5. Sans paiement, changer d'offre avec `docker compose exec php php bin/console vigie:test-plan adresse@exemple.fr pro` (`free`, `pro` ou `ad`). Cette commande n'existe pas en production.

Pour tester le paiement avec PayPal Sandbox :

1. Mettre `PAYPAL_CLIENT_ID` et `PAYPAL_CLIENT_SECRET` de Sandbox dans `app/.env.local`, qui n'est pas versionné. Aucun produit ni plan à créer.
2. Remettre le compte de test à `free` avec `vigie:test-plan` : Vigie refuse d'acheter Pro sur un compte qui l'a déjà.
3. Dans Vigie, cliquer sur « Acheter Pro », payer avec un compte acheteur Sandbox. Le retour sur `/vigie/compte/merci` encaisse la commande et accorde Pro, sans tunnel. Cliquer ensuite sur « Actualiser la licence ».
4. Pour éprouver le webhook (achat dont la page est fermée avant le retour, remboursement) : ouvrir `cloudflared tunnel --url http://localhost:8084` le temps du test, déclarer `https://<tunnel>/vigie/v1/paypal/webhook` dans l'application Sandbox et mettre son identifiant dans `PAYPAL_WEBHOOK_ID`. Le port 8084 ne laisse passer que le webhook. Ne jamais viser 8082 : le mode dev y expose le profiler et les secrets.

## Mise en service

Tester d'abord avec le mode Sandbox de PayPal. Tout passe par Git, jamais par une modification sur le serveur.

1. Sur le serveur, annuler les changements Composer locaux pour que `git pull --ff-only` passe : `git -C app checkout -- composer.json composer.lock symfony.lock config/bundles.php`, puis retirer ce que `git -C app status` montre encore de l'installation manuelle d'API Platform.
2. Lancer `php bin/console vigie:license-key` une seule fois, de préférence en dev. La clé privée va dans un gestionnaire de mots de passe et dans le `.env` du serveur (`LICENSE_SIGNING_KEY`), jamais ailleurs.
3. Choisir un fournisseur d'envoi d'e-mails et renseigner `MAILER_DSN` et `VIGIE_MAIL_FROM`. Déclarer ses enregistrements SPF et DKIM sur raxolyth.com.
4. Dans PayPal Developer, créer une application. Renseigner `PAYPAL_API_BASE`, `PAYPAL_CLIENT_ID` et `PAYPAL_CLIENT_SECRET`. Aucun produit ni plan à créer : les prix sont dans `PaypalClient::PRODUCTS`.
5. Dans PayPal, créer un webhook vers `https://api.raxolyth.com/vigie/v1/paypal/webhook` pour les événements `CHECKOUT.ORDER.APPROVED`, `PAYMENT.CAPTURE.COMPLETED`, `PAYMENT.CAPTURE.REFUNDED` et `PAYMENT.CAPTURE.REVERSED`. Son identifiant devient `PAYPAL_WEBHOOK_ID`.
6. Dans Cloudflare, créer l'enregistrement DNS `api` (même IP que `raxolyth.com`, proxifié), exempter l'hôte `api.raxolyth.com` des défis et du blocage des hébergeurs (Vigie et PayPal ne sont pas des navigateurs) et ajouter une règle de limite de débit sur `api.raxolyth.com/vigie/v1/auth/`. Caddy obtient seul le certificat de `api.raxolyth.com`.
7. Lancer `./deploy.sh`. Il applique la migration et s'arrête si elle échoue.
8. Vérifier `ApiUrl` et `PublicKey` dans `LicenseConfig.cs`, puis lancer `publish.ps1 -Public`.
9. Mettre en place des sauvegardes de MariaDB hors d'OVH : cette base contient désormais des comptes et des achats.

La clé privée de signature ne doit jamais entrer dans Vigie ni dans un dépôt. Changer de clé oblige à publier une nouvelle version et à renouveler tous les jetons.

## Règles appliquées

- Trois offres : Gratuite sans compte, Pro à 19,99 € et AD Windows Hosting à 29,99 €, payées une fois. Une licence par compte, qui garde la commande de l'achat et, s'il a eu lieu, celle du passage de Pro à AD. Une commande d'un autre montant que celui de son produit n'accorde rien.
- 5 appareils en Pro. Une place libérée reste occupée 24 heures. Réglage : `DEVICE_LIMIT` dans `src/Vigie/LicenseManager.php`.
- Jeton valable 7 jours, renouvelé tant que la licence est payée. Un remboursement total, un litige perdu ou un appareil libéré prend donc effet en 7 jours au plus. Un remboursement partiel garde la licence.
- La page de retour `/vigie/compte/merci` appelle PayPal : 20 appels par heure et par IP.
- L'API et les pages du compte ne répondent que sur `api.raxolyth.com` : `raxolyth.com/api/...` et `raxolyth.com/vigie/compte/...` renvoient 404, et `api.raxolyth.com` ne sert rien d'autre (Caddy et le routage Symfony, `vigie.api_host`).
- Aucun jeton ne reste dans une adresse : le retour de PayPal (`?token=…&PayerID=…`, ajoutés par PayPal) et les liens des e-mails sont traités puis redirigés (303) vers une adresse propre. Le jeton de réinitialisation passe dans un cookie `HttpOnly`, `SameSite=Lax`, limité au formulaire. Ces pages sont en `no-store`, `no-referrer`, et absentes du journal nginx.
- Mots de passe : 12 caractères minimum, avec lettres et chiffres. Jetons de session stockés sous forme d'empreinte, avec rotation à chaque renouvellement. Rejouer un ancien jeton ferme la session.
- 5 essais de connexion par 15 minutes pour une IP et une adresse, 20 par heure pour une adresse, 10 e-mails par heure pour une IP.
