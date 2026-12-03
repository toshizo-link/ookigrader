# Third-party assets

## Noto Sans JP

- Asset: `Assets/Fonts/NotoSansJP-Regular.ttf`
- Upstream: <https://github.com/google/fonts/tree/main/ofl/notosansjp>
- Copyright: The Noto Project Authors
- License: SIL Open Font License 1.1
- Local license copy: `Assets/Fonts/OFL.txt`
- Upstream variable font SHA-256: `c2f3b4d463500a2ddcd3849cded1fceeb9fd6d1c32e6cbecd568453ba50fc68f`
- Embedded font SHA-256: `57458d02bb14502d7ae98abe1e2f79b52783ceda9e4628df145faae23a3d31d2`

The embedded font is the static Regular instance of the upstream variable font,
generated with fontTools at `wght=400` with updated instance names. PDFsharp
subsets the static outlines, preserving regular-weight Japanese text in print.
