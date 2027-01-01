"""Read normal session logs in chronological order, excluding emergency files."""
import re


def read_session_logs(directory):
    return b''.join(file.read_bytes() for file in sorted(directory.glob('*'))
                    if re.fullmatch(r'(?:\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d\.\d{3}(?:-\d+)?|vega-operations)\.(?:log|jsonl)', file.name))
