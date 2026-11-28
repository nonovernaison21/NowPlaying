<p align="center">
  <img src="assets/icon.png" width="96" alt="Icône En ce moment">
</p>

<h1 align="center">En ce moment</h1>

<p align="center">
  Une petite app Windows qui affiche joliment la musique en cours : pochette, titre, artiste, progression et contrôles.<br>
  Compatible Apple Musique, Spotify, Deezer, navigateurs… tout ce qui apparaît dans les contrôles média de Windows.
</p>

<p align="center">
  <a href="../../releases/latest"><b>⬇️ Télécharger la dernière version</b></a>
</p>

![Aperçu](assets/apercu.png)

## Fonctionnalités

- **Pochette en grand** avec un fond flou et des halos lumineux qui bougent doucement, aux couleurs de la pochette
- **Titre, artiste, album** avec de petites animations à chaque changement de morceau
- **Lecture / pause, précédent, suivant**
- **Barre de progression** : clic ou glisser pour aller où tu veux dans le titre (y compris dans Apple Musique)
- **Plein écran** sans la barre des tâches (bouton en haut à droite, F11 ou clic sur la pochette)
- **Toujours au premier plan** (bouton punaise)
- **Reste près de l'horloge** quand on ferme la fenêtre, et peut **s'ouvrir toute seule quand la musique démarre**
- Mise en page qui s'adapte : en colonne si la fenêtre est étroite, côte à côte si elle est large
- Coins arrondis, ombre et animations natives de Windows 11

## Installation

1. Va dans [**Releases**](../../releases/latest) et télécharge **un** des deux fichiers :
   | Fichier | Taille | Pour qui |
   |---|---|---|
   | `NowPlaying.exe` | plus lourd | **Recommandé** : marche directement, rien à installer |
   | `NowPlaying-leger.exe` | plus léger | Si tu as déjà le [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) |
2. Lance-le. C'est tout.

> Windows SmartScreen peut afficher « Windows a protégé votre ordinateur » car l'app n'est pas signée : clique sur **Informations complémentaires** puis **Exécuter quand même**.

**Lancer au démarrage de Windows** : clic droit sur l'icône près de l'horloge → *Lancer au démarrage de Windows*. L'app démarre alors cachée et s'ouvre dès que la musique commence.

## Raccourcis

| Touche | Action |
|---|---|
| `Espace` | Lecture / pause |
| `←` / `→` | Titre précédent / suivant |
| `F11` ou `F` | Plein écran |
| `Échap` | Quitter le plein écran |

## Compiler soi-même

Il faut le [SDK .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) sur Windows 10 (2004+) ou 11.

```powershell
cd App
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ..\Programme
```

L'exécutable arrive dans `Programme\NowPlaying.exe`. Les petits scripts `.bat` à la racine servent ensuite à le lancer, créer un raccourci sur le bureau ou activer/désactiver l'ouverture automatique.

## Comment ça marche

- Les infos viennent de l'API Windows des contrôles média (`GlobalSystemMediaTransportControlsSessionManager`).
- Quand une appli ne transmet pas sa pochette, l'app la cherche via l'API publique de recherche iTunes (titre + artiste uniquement).
- Apple Musique n'autorise pas Windows à changer la position de lecture : l'app pilote alors directement sa barre de lecture via l'accessibilité Windows (UI Automation).
- Aucune donnée n'est collectée. La position et la taille de la fenêtre sont mémorisées dans `%LOCALAPPDATA%\NowPlaying`.

## Licence

[MIT](LICENSE)
