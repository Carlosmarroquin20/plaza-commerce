# 0023 - Container images are built by the .NET SDK, pushed to GHCR and signed without keys

**Status:** Accepted
**Date:** 2026-12-10

## Context

Until now Plaza only ran from source: `dotnet run` and Aspire on a developer machine, and test
hosts in CI. Running it anywhere else needs container images, and a deployment that pulls an
image from a registry has to be able to tell that the image is the one this repository's
pipeline built, not one pushed by somebody with a stolen token or a typo-squatted name.

## Decision

**The SDK builds the images.** `dotnet publish -t:PublishContainer` (`deploy/build-images.sh`)
produces one image per service, configured once in `src/Directory.Build.props`. There is no
Dockerfile to keep in step with nine projects.

- Base image: ASP.NET Core 10 on Ubuntu, *chiseled*, pinned by digest. It has no shell and no
  package manager, and runs as a non-root user (uid 1654).
- The service starts as `dotnet <assembly>.dll` (`UseAppHost=false`), so the build needs no
  platform-specific package and the locked restore is the same on every machine.
- Images carry the OCI `source` label, which links each GHCR package to this repository.

**GHCR, by digest.** On every push to `main` the Deploy workflow pushes the images to
`ghcr.io/<owner>/plaza-<service>`, tagged with the commit, and from then on uses only their
digests. A tag can be moved to other content; a digest cannot.

**Keyless signing with Sigstore.** Each digest is signed with `cosign sign`, using the
workflow's own OIDC identity from GitHub: Fulcio issues a short-lived certificate for
`https://github.com/<repo>/.github/workflows/deploy.yml@refs/heads/main`, and the signature is
recorded in the Rekor transparency log. There is no private key to store, rotate or leak.

**Verified before use.** The same workflow, before it deploys, runs `cosign verify` on every
digest with that exact identity and GitHub's issuer, and stops if one fails. To show the check
is not a formality, it also verifies the first image against another repository's identity and
fails if that is accepted.

## Consequences

- An image is only deployed if this workflow, on `main`, built and signed it. A pushed image
  without a signature, or signed by any other workflow, branch or repository, is refused.
- The check runs in the pipeline, not in the cluster. Something that deploys around the
  pipeline (`kubectl` by hand) is not stopped; an admission controller would stop it (below).
- Pull requests build and test images but never publish or sign them: code from a branch does
  not get the identity of `main`.
- The repository is public and so is the transparency log: the signing identity (repository,
  workflow, branch, commit) is public. For a private repository that would be a disclosure to
  weigh.
- Images of services that use Kafka are about 240 MB, because the Kafka client ships native
  libraries for every platform and the publish is not trimmed to one. Building for a single
  runtime would halve them at the cost of platform-specific lock files.
- No SBOM or build provenance is attached yet; the signature says who built an image, not what
  is in it.

## Alternatives considered

- **Dockerfiles.** The usual way, and nine files that must follow every project change. The SDK
  already knows the project's output, runtime and port.
- **A key pair for cosign, stored as a repository secret.** Works the same in the cluster and
  adds a long-lived secret that can leak and must be rotated, for no gain in a public repository.
- **Docker Content Trust (Notary v1).** Being retired; tied to a single registry setup.
- **GitHub artifact attestations (`actions/attest-build-provenance`).** Also keyless and also
  Sigstore underneath, with provenance included. A good addition; cosign was chosen first
  because the same `cosign verify` works outside GitHub and in an admission controller.
- **Enforcing signatures at admission (Sigstore policy-controller, Kyverno).** The right place
  for the check in a long-lived cluster. In a cluster that exists for ten minutes and is
  deployed only by the pipeline, verifying in the pipeline gives the same guarantee with one
  less component; the policy would be the next step for a real environment.
