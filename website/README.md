# Documentation site

The site published on GitHub Pages. It is a [VitePress](https://vitepress.dev) project with a custom theme and no content of its own: `scripts/sync-content.mjs` copies the repository's Markdown into it and rewrites the links.

| Site section | Source |
|---|---|
| Landing page | `.vitepress/theme/components/HomePage.vue`; the "What it does differently" list and the area table come from the repository `README.md` |
| Docs | `docs/*.md` |
| Domain guides | `skills/unity-mcp/references/domains/*.md` |
| Reference | `skills/unity-mcp/references/*.md` |
| Changelog and community policies | `CHANGELOG.md`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `SECURITY.md` |

To change a page, edit its source file. The copies under `website/docs/`, `website/guides/` and `website/reference/` are generated and ignored by git.

## Commands

Run these in `website/`. Node.js 20 or newer.

```bash
npm ci           # once
npm run dev      # sync the content, then serve with live reload
npm run build    # sync the content, then build into .vitepress/dist
npm run preview  # serve the built site
```

`npm run dev` copies the content once at start. Run `npm run sync` in a second terminal after editing a source file.

The build fails on a dead link between pages, which is the check that the Markdown sources still point at each other correctly.

## Environment variables

| Variable | Purpose |
|---|---|
| `SITE_BASE` | Path the site is served under, for example `/unity-mcp`. The Pages workflow sets it. Local builds serve from `/`. |
| `SITE_REPOSITORY` | Repository URL used for GitHub links and install commands. Defaults to the `repository` field of the root `package.json`. |

## Publishing

`.github/workflows/pages.yml` builds the site on every push to `main` that touches a source file and deploys it to GitHub Pages. Pull requests only build. In the repository settings, set **Pages → Source** to **GitHub Actions** once.
