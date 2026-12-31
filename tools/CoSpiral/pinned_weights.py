"""Reader for the one SHA-pinned F32 checkpoint, using only the included torch."""
import hashlib
import json
from pathlib import Path

import torch

SHA = 'e27a35dc2af188f2cd6860bc3718d2a6d80b897695292002c8c7f5a6ffceccaa'


def load_file(filename):
    data = bytearray(Path(filename).read_bytes())
    if hashlib.sha256(data).hexdigest() != SHA:
        raise ValueError('CoSpiral checkpoint hash mismatch')
    offset = 8 + int.from_bytes(data[:8], 'little')
    tensors = {}
    for key, info in json.loads(data[8:offset]).items():
        begin, end = info['data_offsets']
        if info['dtype'] != 'F32' or (end - begin) % 4:
            raise ValueError(f'Unexpected tensor format for {key}')
        tensors[key] = torch.frombuffer(data, dtype=torch.float32, offset=offset + begin,
                                        count=(end - begin) // 4).view(info['shape'])
    return tensors
