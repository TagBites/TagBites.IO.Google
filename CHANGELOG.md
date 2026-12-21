# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.1.0] - 2026-12-22

### Changed
- Requires `TagBites.IO` 2.1.0.
- The `FullName` of every link starts with `/` and maps to the object name without it, so `x` and `/x` name the same object. Previously `/x` named a separate object, which is no longer reachable.
- `Delete(true)` on the root directory deletes every object in the bucket, previously it deleted at most the objects whose names start with `/`.
- A listing skips an object whose name has an empty segment, e.g. `docs//notes.txt`, so a copy, a sync and a move to another file system leave it out. Previously an object such as `docs//` made the listing throw `InvalidOperationException`.

### Fixed
- The bucket root can be read and listed through `GetDirectory("/")`, previously it showed at most the objects whose names start with `/`.
- A directory with a dot in its name, e.g. `v1.2`, exists and can be moved and deleted, previously it was reported as missing.
- A directory without a marker object, e.g. `docs` when only `docs/notes.txt` exists, exists and is listed. Previously it was reported as missing and a copy of its parent skipped its files.
- An object whose name ends with `/` is a directory whatever its content type, previously it was listed as a file.
- `Create` of the root directory does nothing, e.g. in `Copy` with `overwrite` onto the root directory, previously it threw `InvalidOperationException` and left an object named `/` in the bucket.

## [2.0.0] - 2026-08-23

### Changed
- Requires `TagBites.IO` 2.0.0.
- The license is Apache-2.0, previously MIT.
- Depends on `Google.Cloud.Storage.V1` 4.15.0, previously 4.7.0.
- `GoogleFileSystem.Create` validates its arguments before parsing the credential, so a `null` bucket name raises `ArgumentNullException` instead of a credential error.

### Fixed
- Moving a directory moved only its marker object and returned file info instead of directory info.
- Deleting a directory recursively left its contents in the bucket.
- Writing with `overwrite` set to `false` replaced an existing object instead of throwing.
- The MD5 hash was exposed in its raw Base64 form and failed when the value was missing.
- Timestamps are reported in local time, like every other provider.
- A link info lookup swallowed real errors and reported the link as missing.

## [1.0.0] - 2024-05-24

### Added
- First release. Google Cloud Storage support for `TagBites.IO`.

[2.1.0]: https://github.com/TagBites/TagBites.IO.Google/compare/2.0.0...2.1.0
[2.0.0]: https://github.com/TagBites/TagBites.IO.Google/compare/1.0.0...2.0.0
[1.0.0]: https://github.com/TagBites/TagBites.IO.Google/releases/tag/1.0.0
