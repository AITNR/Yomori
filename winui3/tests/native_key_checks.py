"""Verify keyboard dispatch exports and validation without connecting or sending input."""

import argparse
import ctypes as c
import os
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dll', type=Path)
    path = parser.parse_args().dll.resolve(strict=True)
    with os.add_dll_directory(str(path.parent)):
        native = c.CDLL(str(path))
        enqueue, receipt = native.ycn_rdp_send_key_tracked, native.ycn_rdp_key_receipt
        enqueue.argtypes = [c.c_int, c.c_int, c.c_int, c.c_uint16, c.POINTER(c.c_uint64)]
        receipt.argtypes = [c.c_int, c.c_uint64, c.POINTER(c.c_int)]
        enqueue.restype = receipt.restype = c.c_int
        cancel = native.ycn_rdp_cancel_key_down
        cancel.argtypes = [c.c_int, c.c_uint64]
        cancel.restype = c.c_int
        version = native.ycn_rdp_key_tracking_api_version
        version.argtypes = []
        version.restype = c.c_uint32
        assert version() == 1
        ticket, outcome = c.c_uint64(42), c.c_int(99)
        assert enqueue(0, 1, 0, 0x32, None) == -1
        assert enqueue(0, 1, 0, 0, c.byref(ticket)) == -1
        assert enqueue(0, 2, 0, 0x32, c.byref(ticket)) == -1
        assert enqueue(0, 1, 2, 0x32, c.byref(ticket)) == -1
        assert enqueue(0, 1, 0, 0x32, c.byref(ticket)) == -8
        assert ticket.value == 0
        assert receipt(0, 0, c.byref(outcome)) == -1
        assert receipt(0, 1, None) == -1
        assert receipt(0, 1, c.byref(outcome)) == -4
        assert outcome.value == 0
        assert cancel(0, 0) == -1
        assert cancel(0, 1) == -4
    print('PASS 13 native keyboard ABI assertions (no connection or input)')


if __name__ == '__main__':
    main()
