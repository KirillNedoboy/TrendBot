# DATA-001: offline quota and seal experiment

Run from the repository root, Python 3.11 standard library only:

    python -B tools/okx_capture_safety/capture.py
    python -B tools/okx_capture_safety/test_capture.py -v

This is not an OKX client, raw data format, replay implementation, or a change
to the .NET command. Both entry points use tiny synthetic temporary folders and
injected free-space values; do not use the simulated value for live admission.

Contract: one trusted private local parent, one writer, no external mutation,
nonblocking finite producer, sequence starts at 1. Budget is the sum of logical
file lengths (16 bytes per synthetic pair of unsigned big-endian 64-bit integers
plus a 56-byte seal with magic/count/cap/SHA-256 of frames). Pass the same
budget to capture and validate. Admission checks space before writes including
the future seal. A duplicate, gap, short write, quota violation or interruption
before sealing leaves no valid session. Never resume into the same directory.
Check the complete session offline after the writer exits. A seal proves
structural consistency only, not successful fsync, origin or all expected
messages; explicitly failed writers must still be quarantined even if sealed.

Neither the byte cap nor the pre-write space checks reserve physical blocks,
directory metadata or protect against external disk activity. Deadline checks
do not interrupt blocking producers or OS calls. A production implementation
still needs real source receipts, expected coverage, loss accounting, a
durable crash protocol, guarded I/O and separately approved disk/API budgets.

The seal is first pending.bin, then renamed to complete.bin after fsync and
close. Rename does not add a second payload to the logical budget. This is
not a directory persistence guarantee after power loss, NTFS allocation
accounting, or a defense against reparse points in an untrusted tree.

## Independent checks

From the repository root:

    python -B -m unittest discover -s tools/okx_capture_safety
    python -B tools/okx_capture_safety/disk_receipt.py

The disk receipt only reads the fixed Windows C: volume. Its expected exit
code is 2 (NO-GO), even if free space meets the configured floor: one sample
does not establish the bound on competing writes, shared IP budget, or capture
coverage. It cannot start any network or capture operation.

`verify_bundle.verify_bundle(directory, expected_summary_sha256)` is a separate
library-only integrity check for the known one- or two-row synthetic .NET
publication fixtures. Use it after the writer exits, in a private stable
directory, with the expected summary digest from independent trusted evidence.
It cannot accept live output or certify complete exchange coverage, and does not
replace the binary seal check of the earlier Python experiment.
