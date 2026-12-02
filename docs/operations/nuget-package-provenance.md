# NuGet package provenance

Use the actual checked-out branch and commit when producing a package from source. Pass these values as `RepositoryBranch` and `RepositoryCommit` to `dotnet pack`. For a detached checkout, omit the branch and record the exact commit. Verify the resulting `repository` element in the nuspec.

For a metadata-only repack from existing binaries, keep the original `repository.commit` and omit `repository.branch`. Record the SHA-256 of the original package and compare the member hashes before accepting the repack. This keeps the DLL provenance tied to the original build.

Check that all AIKernel dependencies are exact ranges such as `[0.3.0]`. When restoring against the release packages, use `UseAIKernelContractSource=false` where the project supports a choice between a package reference and a source project. Review the resulting dependency groups, particularly for projects with source references.

Keep the published 0.3.0 and 0.3.1 base versions in release records. For maintenance packages, increment the fourth segment of the package being updated and pin updated dependencies to their respective maintenance versions.
