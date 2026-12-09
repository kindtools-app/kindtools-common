# Kindtools release checklist

The same steps for every Kindtools app release. Open a **Release** issue in the app's repository
(template: *Release*) and tick the boxes as you go. One release = one issue = one card on the
[Kindtools board](https://github.com/orgs/kindtools-app/projects).

## Board columns

| Column | Meaning |
|---|---|
| **Backlog** | An idea or a bug. One issue per item. Not planned yet. |
| **Now** | Being built for the next release. Keep this short (a few items). |
| **PC test** | Built and waiting for a manual test on a real Windows PC. |
| **Released** | Shipped on GitHub and submitted to the Microsoft Store. |

## Steps

1. **Scope** – pick the issues for the release, move them to *Now*, set the version number.
   Do not change scope mid-release; new ideas go to *Backlog*.
2. **Mockup** – for any visible UI change, a mockup or screenshot is agreed before coding.
3. **Code** – one release branch, tests pass in CI, version bumped in the project file.
4. **PC test** – run the portable build on a real PC: first start, upgrade from the previous
   version, every language that changed. Move the issues to *PC test* until confirmed.
5. **GitHub release** – push a `vX.Y.Z` tag; the workflow builds, attests and drafts the release
   (exe, portable zip, SHA256SUMS). Write short release notes, then publish the draft.
6. **Microsoft Store** – upload the MSIX built with the real Store identity, update screenshots
   if the UI changed, fill *What's new in this version* in all six languages (EN, PL, DE, FR, ES, IT).
7. **Close** – move the issues to *Released*, update the website if needed.

## What is public and what is private

- **Public** (this organization): source code, tests, build scripts, workflows, LICENSE,
  PRIVACY, README, release notes, screenshots made with demo data.
  Public commits are authored by *Kindtools*.
- **Private** (outside this organization): working notes and hand-off files, the real Store
  identity values, Partner Center details, personal data of any kind.
  Public copies keep placeholders where a private value is needed.
- Before every public push, check the diff for names, paths from a personal machine,
  real device names and private notes.
