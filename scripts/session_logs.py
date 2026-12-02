"""Read normal JSONL session logs in chronological order, excluding crash journals."""


def read_session_logs(directory):
    return b''.join(file.read_bytes() for file in sorted(directory.glob('*.jsonl'))
                    if not file.name.endswith('.critical.jsonl'))
