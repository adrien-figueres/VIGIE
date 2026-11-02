# Comptes et licences de Vigie

L'API du site raxolyth.com gère les comptes et signe les licences, PayPal encaisse les abonnements. Son adresse et sa clé publique sont dans `Core\Licensing\LicenseConfig.cs`.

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
| `POST billing` | Ouvre un abonnement, change d'offre, résilie |
| `POST paypal/webhook` | Seule porte d'entrée des droits payants |

## Test en local

Tout tourne dans le Docker de dev, sans toucher à la production.

1. Lancer `docker compose up -d` dans le projet du site, puis `publish.ps1` dans Vigie.
2. Ouvrir `dist\Vigie.exe`. Son serveur, Production ou Local, se choisit dans la page Compte et reste affiché dans la barre du haut. Chaque serveur garde sa session.
3. Local signe avec la clé de dev de `app/.env.local`, jamais avec celle de production : sa moitié publique est dans `LicenseConfig.cs`. Si `vigie:license-key` la remplace, mettre à jour les deux.
4. Sur Local, créer un compte dans Vigie. L'e-mail de confirmation arrive dans Mailpit, sur http://localhost:8025. Aucun e-mail ne sort réellement.
5. Sans paiement, changer d'offre avec `docker compose exec php php bin/console vigie:test-plan adresse@exemple.fr pro` (`free`, `premium` ou `pro`). Cette commande n'existe pas en production.

Pour tester le paiement avec PayPal Sandbox :

1. Mettre `PAYPAL_CLIENT_ID` et `PAYPAL_CLIENT_SECRET` de Sandbox dans `app/.env.local`, qui n'est pas versionné. Lancer une seule fois `php bin/console vigie:paypal-catalog`, qui crée le produit et les deux plans, puis y ajouter les lignes `PAYPAL_PLAN_PREMIUM` et `PAYPAL_PLAN_PRO` qu'elle affiche.
2. PayPal doit joindre le webhook : ouvrir `cloudflared tunnel --url http://localhost:8084` le temps du test. Le port 8084 ne laisse passer que le webhook. Ne jamais viser 8082 : le mode dev y expose le profiler et les secrets.
3. Déclarer `https://<tunnel>/vigie/v1/paypal/webhook` dans l'application Sandbox, puis mettre son identifiant dans `PAYPAL_WEBHOOK_ID`. L'adresse d'un tunnel rapide change à chaque lancement.
4. Remettre le compte de test à `free` avec `vigie:test-plan` : un abonnement fictif `TEST-` ferait échouer l'appel à PayPal.
5. Payer avec un compte acheteur Sandbox. L'offre s'active dans Vigie après le webhook.

## Mise en service

Tester d'abord avec le mode Sandbox de PayPal. Tout passe par Git, jamais par une modification sur le serveur.

1. Sur le serveur, annuler les changements Composer locaux pour que `git pull --ff-only` passe : `git -C app checkout -- composer.json composer.lock symfony.lock config/bundles.php`, puis retirer ce que `git -C app status` montre encore de l'installation manuelle d'API Platform.
2. Lancer `php bin/console vigie:license-key` une seule fois, de préférence en dev. La clé privée va dans un gestionnaire de mots de passe et dans le `.env` du serveur (`LICENSE_SIGNING_KEY`), jamais ailleurs.
3. Choisir un fournisseur d'envoi d'e-mails et renseigner `MAILER_DSN` et `VIGIE_MAIL_FROM`. Déclarer ses enregistrements SPF et DKIM sur raxolyth.com.
4. Dans PayPal Developer, créer une application. Renseigner `PAYPAL_API_BASE`, `PAYPAL_CLIENT_ID` et `PAYPAL_CLIENT_SECRET`, lancer `php bin/console vigie:paypal-catalog` une seule fois, puis renseigner `PAYPAL_PLAN_PREMIUM` et `PAYPAL_PLAN_PRO`.
5. Dans PayPal, créer un webhook vers `https://api.raxolyth.com/vigie/v1/paypal/webhook` pour les événements `BILLING.SUBSCRIPTION.*` et `PAYMENT.SALE.COMPLETED`. Son identifiant devient `PAYPAL_WEBHOOK_ID`.
6. Dans Cloudflare, créer l'enregistrement DNS `api` (même IP que `raxolyth.com`, proxifié), exempter l'hôte `api.raxolyth.com` des défis et du blocage des hébergeurs (Vigie et PayPal ne sont pas des navigateurs) et ajouter une règle de limite de débit sur `api.raxolyth.com/vigie/v1/auth/`. Caddy obtient seul le certificat de `api.raxolyth.com`.
7. Lancer `./deploy.sh`. Il applique la migration et s'arrête si elle échoue.
8. Vérifier `ApiUrl` et `PublicKey` dans `LicenseConfig.cs`, puis lancer `publish.ps1 -Public`.
9. Mettre en place des sauvegardes de MariaDB hors d'OVH : cette base contient désormais des comptes et des abonnements.

La clé privée de signature ne doit jamais entrer dans Vigie ni dans un dépôt. Changer de clé oblige à publier une nouvelle version et à renouveler tous les jetons.

## Règles appliquées

- Une licence par compte, un abonnement PayPal par licence.
- 2 appareils en Premium, 5 en Pro. Une place libérée reste occupée 24 heures. Réglage : `DEVICE_LIMITS` dans `src/Vigie/LicenseManager.php`.
- Jeton valable 7 jours. Une résiliation, une suspension ou un appareil libéré prend donc effet en 7 jours au plus, ou à la fin de la période payée pour une résiliation.
- Un prélèvement refusé laisse 3 jours de tolérance.
- Mots de passe : 12 caractères minimum, avec lettres et chiffres. Jetons de session stockés sous forme d'empreinte, avec rotation à chaque renouvellement. Rejouer un ancien jeton ferme la session.
- L'API et les pages du compte ne répondent que sur `api.raxolyth.com` : `raxolyth.com/api/...` et `raxolyth.com/vigie/compte/...` renvoient 404, et `api.raxolyth.com` ne sert rien d'autre (Caddy et le routage Symfony, `vigie.api_host`).
- Aucun jeton ne reste dans une adresse : le retour de PayPal (`?token=…&PayerID=…`, ajoutés par PayPal) et les liens des e-mails sont traités puis redirigés (303) vers une adresse propre. Le jeton de réinitialisation passe dans un cookie `HttpOnly`, `SameSite=Lax`, limité au formulaire. Ces pages sont en `no-store`, `no-referrer`, et absentes du journal nginx.
- 5 essais de connexion par 15 minutes pour une IP et une adresse, 20 par heure pour une adresse, 10 e-mails par heure pour une IP.
