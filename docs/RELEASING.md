<sub>[README](../README.md) › [Docs](README.md) › Releasing</sub>

# 📦 Versioning and releases

How a `d365fo` build is identified, what a release contains, and how to install a specific one.

## Version identity

```sh
d365fo --version
# 0.2.0+5ef6a7d0c0e4…        version + the commit it was built from

d365fo version --output json
# { "version": "0.2.0", "commit": "5ef6a7d0c0e4…", "informationalVersion": "0.2.0+5ef6a7d0c0e4…", … }
```

- The version is set once, in `Directory.Build.props` (`VersionPrefix` and `VersionSuffix`).
  The CLI, `d365fo-cli-mcp` (its `serverInfo.version`), the bridge and SARIF output all report it.
- The commit is added by the .NET SDK when the build runs in a git checkout. A build from a
  source archive reports the version alone. The commit is `HEAD`: uncommitted changes are not
  visible in it.
- A **release** reports a version without a suffix (`0.2.0`). A build between releases reports
  `-dev` (`0.3.0-dev+<commit>`), which names the commit and no release.

## Versioning policy

[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html). The public surface the number
describes:

- command, argument and option names;
- the JSON envelope (`ok` / `data` / `error.code` / `error.hint`) and the error codes;
- MCP tool names and input schemas;
- configuration keys (environment variables and `settings.json`);
- the index database, as far as it affects users (whether an upgrade needs a re-extract).

| Change | From 1.0.0 | While 0.y.z |
|---|---|---|
| Removes or changes part of that surface | major | minor |
| Adds to it | minor | minor |
| Fixes behaviour only | patch | patch |

While the major version is `0`, a minor release may break compatibility; its notes say what and
how to adapt.

## Tags and release notes

- A release is the annotated tag `v<version>` (`v0.2.0`; a pre-release is `v0.3.0-rc.1`) on a
  commit of `main` whose `Directory.Build.props` states exactly that version.
- **Tags are immutable.** A published tag is never moved or reused. A bad release is superseded
  by the next patch version. Protect `v*` with a repository tag ruleset so this is enforced.
- The notes are the release's `## [<version>] - <date>` section of
  [CHANGELOG.md](../CHANGELOG.md). They state compatibility requirements: whether the index needs
  a re-extract (schema version change), and anything required of the bridge or the D365FO
  platform. GitHub limits the body to 125 000 characters: keep the section a summary and put
  long per-change entries under a separate `## ` heading below it.

## What a release publishes

`.github/workflows/release.yml` runs on the tag, checks it against the source version, runs the
tests, and attaches to the GitHub release:

| Asset | Contents |
|---|---|
| `d365fo-cli-<version>-win-x64.zip` | `bin\d365fo.exe`, `mcp\d365fo-cli-mcp.exe`, `D365FO.Bridge\`, `LICENSE` |
| `d365fo-cli-<version>-linux-x64.tar.gz` | `bin/d365fo`, `mcp/d365fo-cli-mcp` |
| `SHA256SUMS` | Checksums of the archives |

The binaries are self-contained (no .NET runtime needed; the bridge uses the .NET Framework 4.8
that a D365FO VM already has). They are not code-signed. There is no macOS build after 0.3.1;
its npm packages are deprecated, not unpublished (see below).

## npm packages

The workflow's `npm` job makes three packages from the release archives. The one a user installs
is unscoped; the platform packages, which only npm installs, are in the npm scope
`@dynamics365ninja` (npm's spam detection refused their unscoped names):

| Package | Contents |
|---|---|
| `d365fo-cli` | The Node launcher behind the `d365fo` and `d365fo-cli-mcp` commands |
| `@dynamics365ninja/d365fo-cli-win32-x64` | `bin`, `mcp`, `D365FO.Bridge` |
| `@dynamics365ninja/d365fo-cli-linux-x64` | `bin`, `mcp` |

The platform packages are `optionalDependencies` of `d365fo-cli` at the same version, so npm
installs the one that matches the machine; none runs an install script. The launcher sources are
in `npm/`, and `scripts/build-npm-packages.mjs` stamps the version. The scope is spelled in
`npm/d365fo-cli/launcher/launch.js` (`PLATFORM_SCOPE`), `scripts/smoke-npm-package.mjs`, the
publish step of `release.yml` and `src/D365FO.Core/Ops/Installation.cs` (`NpmPlatformScope`),
which recognises an npm installation by it.

npm names the tarball of a scoped package without the `@` and with `-` for the `/`:
`dynamics365ninja-d365fo-cli-win32-x64-<version>.tgz`; the launcher's is `d365fo-cli-<version>.tgz`. The tarballs are attached to every release run as
the artifact `npm-packages`. They are published only when the repository variable `NPM_PUBLISH`
is `true`. A version with a suffix goes to the `next` dist-tag, any other to `latest`.

### Publishing for the first time

npm configures a trusted publisher in the settings of a package, so each package is first
published by hand, once:

1. On npmjs.com, create the organization `dynamics365ninja` (free for public packages), or
   publish from the npm account of that name: the platform packages' scope has to be one you can
   publish to.
2. Cut the release with `NPM_PUBLISH` unset, and download the tarballs of its run (works in
   PowerShell and bash; put the release's tag in `--branch`):

   ```sh
   gh run download $(gh run list --repo dynamics365ninja/d365fo-cli --workflow release.yml --branch v<version> --limit 1 --json databaseId -q ".[0].databaseId") --repo dynamics365ninja/d365fo-cli -n npm-packages -D npm-packages
   ```

   Or from the run's page on GitHub: Artifacts, `npm-packages`, then unzip it into `npm-packages`.
3. `npm login`, then publish the two platform packages and the launcher **last**:

   ```sh
   npm publish ./npm-packages/dynamics365ninja-d365fo-cli-win32-x64-<version>.tgz --access public
   # … linux-x64, then:
   npm publish ./npm-packages/d365fo-cli-<version>.tgz --access public
   ```

4. On npmjs.com, in the settings of **each** of the three packages, add a trusted publisher:
   GitHub Actions, organization `dynamics365ninja`, repository `d365fo-cli`, workflow filename
   `release.yml`, with direct `npm publish` allowed. A new configuration expires unless it is
   used for a successful publish within 2 days, so do this shortly before the next release, or
   expect to add it again.
5. Set the repository variable: `gh variable set NPM_PUBLISH --body true`.

### Retired platforms

macOS (`darwin-x64`, `darwin-arm64`) was published up to 0.3.1. Its packages stay in the
registry and are deprecated instead of unpublished: `d365fo-cli@0.3.1` names them as
`optionalDependencies`, npm's unpublish policy refuses a package other packages depend on, and a
removed name and version can never be published again.

```sh
npm deprecate @dynamics365ninja/d365fo-cli-darwin-arm64 "macOS is no longer built after 0.3.1. Run the linux-x64 build in a container."
npm deprecate @dynamics365ninja/d365fo-cli-darwin-x64 "macOS is no longer built after 0.3.1. Run the linux-x64 build in a container."
```

On a Mac, the launcher of a later release names 0.3.1 as the last version with a macOS build.

Renaming `release.yml` breaks publishing until all five configurations name the new file.

## CLI and bridge compatibility

The CLI and `D365FO.Bridge.exe` talk over a JSON protocol that has no version negotiation, so the
only supported combination is **both from the same release (the same commit)**. Release archives
and the installers keep them together. `d365fo doctor` reports `bridge.version` and warns when the
bridge it would start is a different build.

## Installing a specific release

With npm:

```sh
npm install -g d365fo-cli@0.3.0     # an npm installation moves with: d365fo update --to 0.3.0
```

With the installer (builds from the tagged source):

```powershell
$env:D365FO_CLI_VERSION = 'v0.2.0'
irm https://raw.githubusercontent.com/dynamics365ninja/d365fo-cli/main/install.ps1 | iex
```

```sh
curl -fsSL https://raw.githubusercontent.com/dynamics365ninja/d365fo-cli/main/install.sh | D365FO_CLI_VERSION=v0.2.0 bash
```

The same command with another tag upgrades or downgrades. Without the variable the installer
returns the checkout to `main` and builds its latest commit.

From a release archive: download it, verify it against `SHA256SUMS`, extract it, and put `bin` on
`PATH`. Keep `D365FO.Bridge` beside `bin`, where the CLI looks for it.

From source:

```sh
git clone --branch v0.2.0 https://github.com/dynamics365ninja/d365fo-cli.git
```

## Cutting a release

1. On a branch: remove `<VersionSuffix>` from `Directory.Build.props` (set `VersionPrefix` if the
   changes call for a different number than the one in development).
2. In `CHANGELOG.md`, rename `## [Unreleased]` to `## [<version>] - <date>`, add an empty
   `## [Unreleased]` above it, and write the compatibility notes. Check the result with
   `./scripts/get-release-notes.ps1 -Version <version>`.
3. Open a pull request and merge it once CI is green.
4. Tag the merge commit and push the tag:

   ```sh
   git switch main && git pull --ff-only
   git tag -a v<version> -m "d365fo-cli <version>"
   git push origin v<version>
   ```

   Pushing the tag is the whole publishing step: the release workflow creates the GitHub release,
   with its notes and assets. **Do not create the release by hand** (the GitHub UI or
   `gh release create`). The workflow then fails with `a release with the same tag name already
   exists`, and that release has no assets. To recover, delete the release but keep the tag
   (no `--cleanup-tag`), and re-run the failed job:

   ```sh
   gh release delete v<version>
   gh run rerun <run-id> --failed
   ```

5. Check the release workflow and the published release.
6. In a follow-up pull request, set `VersionPrefix` to the next version and restore
   `<VersionSuffix>dev</VersionSuffix>`.
