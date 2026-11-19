# artwork ? development record

Public documentation: [current contract](../docs/artwork.md).

## Verification

Build and focused checks use isolated fixtures; installed Jellyfin data is untouched.
API checks cover authentication/admin enforcement, multipart upload, invalid and
oversized files, new image paths, resize options, fallback, reset, stable IDs,
removal/cleanup and HEAD. Image-processor integration is checked through a test
double; actual Jellyfin encoder execution and Roku display require deployment checks.
Existing metadata tests exercise the relocated poster route and resize contract.
Browser checks use the actual config HTML with mocked artwork responses in headless
Edge, including upload/reset, failure feedback, empty libraries and mobile layout.

```powershell
dotnet build Starfin.Dvd.slnx -c Release --no-restore
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release --no-build --no-restore
dotnet run --project tests/Starfin.Dvd.Metadata.Checks -c Release --no-build --no-restore
node tests/artwork-ui-checks.cjs
node tests/folder-picker-checks.cjs
```

Windows package 0.1.39 includes the original artwork feature. Windows package
0.1.40 includes the single-library UI adjustment, home-image ETag revalidation,
and removal of the title-card selection outline. The Release plugin/checks build passed, along with 22 focused
home-image cache checks and 80 existing artwork, hardening, migration and client
checks. Cache checks cover matching, weak, list and wildcard validators, GET/HEAD,
private cache headers, versioned URLs, authentication, replacement/reset and resized
output through the image-processor test double. Roku cache behavior remains unverified.
No deployment or frontend implementation is included.

The subsequent `/Info` and `tag` contract changes are included in Windows package
0.1.41. Plugin and helper Release builds passed with no warnings or errors; runtime
tests and deployment checks have not been performed for this contract. The checks
described above apply to the previous contract; existing checks still need updating
when test changes are authorized.
