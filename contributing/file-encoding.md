# Text file encoding

All **text** files in the repository (`.md`, `.cpp`, `.h`, `.py`, `.xml`, `.rc`,
skills such as `.cursor/skills/**/SKILL.md`, etc.) must be **UTF-8 without a BOM**.

On Windows, assistant tools sometimes create files as **UTF-16 LE** (BOM `FF FE`).
Such files behave like binary files in the IDE/build, break diffs, and cannot be read
correctly with Read.

## Required for assistants

**Immediately after creating or overwriting a file**, check its encoding **before**
editing it further or adding content.

It is safer to fix UTF-16 while the file is **empty or nearly empty** (a heading and
a few lines) than after adding substantial content.

## How to check

Signs of UTF-16:

- Read/editor reports that the file is “binary” or unreadable;
- first bytes are `FF FE` (UTF-16 LE) or `FE FF` (UTF-16 BE);
- in a byte dump, every other byte of an ASCII character is `00`.

Check with:

```bat
python -c "from pathlib import Path; p=Path(r'path\to\file'); b=p.read_bytes()[:4]; print(b)"
```

Expected for UTF-8: `b'---'`, `b'// '`, `b'# '` — with **no** leading `b'\xff\xfe'`.

## How to fix

### Empty or newly created file

```bat
python -c "from pathlib import Path; p=Path(r'path'); p.write_text('', encoding='utf-8', newline='\n')"
```

Then write the content with `write_text(..., encoding='utf-8')` or StrReplace.

### File already has content

```bat
python -c "from pathlib import Path; p=Path(r'path'); t=p.read_text(encoding='utf-16'); p.write_text(t, encoding='utf-8', newline='\n')"
```

If `utf-16` cannot read the file, stop and ask the user.

### New files under `.cursor/`

If Write produces UTF-16: first create an empty UTF-8 file with Python, then fill
it and recheck the bytes.

## Do not

- Leave UTF-16 “for later”.
- Convert a large file blindly if reading it fails.
- Add a UTF-8 BOM without a specific need.
