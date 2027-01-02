"""Pure in-memory counterexamples for the rules in test_log_usage. No production I/O or clock sleeps."""
import asyncio
from dataclasses import dataclass, replace
from pathlib import Path
import re
import unittest


SRC = Path(__file__).resolve().parents[2] / 'src'
SCAN = (SRC / 'Yomori.Host/HostState.LogUsage.cs').read_text(encoding='utf-8-sig')
ARCHIVE = (SRC / 'Yomori.App/Services/RawLogArchive.cs').read_text(encoding='utf-8-sig')


def limit(code, name):
    # Only decimal constants and products are accepted. Never evaluate source text.
    value = 1
    expression = re.search(name + ' = ([0-9L *]+);', code).group(1)
    for factor in expression.replace('L', '').split('*'):
        value *= int(factor)
    return value


ENTRIES = limit(SCAN, 'MaxEntries')
FILES = limit(ARCHIVE, 'MaxRootArchives')
BYTES = limit(ARCHIVE, 'MaxRootBytes')
SINGLE = limit(ARCHIVE, 'MaxArchiveBytes')


@dataclass(frozen=True)
class Entry:
    key: str
    identity: int
    size: int = 0
    written: int = 1
    safe: bool = True
    managed: bool = True


def complete(first, second):
    # Entries model metadata returned from an enumeration, including ignored names.
    expected = {}
    total = 0
    for verify, records in ((False, first), (True, second)):
        for visited, item in enumerate(records, 1):
            if visited > ENTRIES or not item.safe:
                return None
            if not item.managed:
                continue
            if verify:
                if expected.pop(item.key, None) != item:
                    return None
                continue
            if (item.key in expected or len(expected) >= FILES or not 0 <= item.size <= SINGLE or
                    item.size > BYTES - total):
                return None
            total += item.size
            expected[item.key] = item
        if not verify:
            count = len(expected)
    return None if expected else (count, total)


class ArchiveCases(unittest.TestCase):
    def test_unrelated_names_consume_the_shared_budget_in_either_pass(self):
        managed = Entry('local/one', 10, 512)
        ignored = Entry('other', 11, managed=False)
        full = [managed] + [ignored] * (ENTRIES - 1)
        self.assertEqual((1, 512), complete(full, list(reversed(full))))
        self.assertIsNone(complete(full + [ignored], full))
        self.assertIsNone(complete(full, full + [ignored]))

    def test_file_count_individual_size_and_total_size_edges(self):
        self.assertEqual((0, 0), complete([], []))
        for count, size in ((FILES, 0), (1, SINGLE), (BYTES // SINGLE, SINGLE)):
            data = [Entry(str(i), i, size) for i in range(count)]
            self.assertEqual((count, size * count), complete(data, list(reversed(data))))
            too_many = data + [Entry('extra', 42, 1 if count != 1 else SINGLE + 1)]
            self.assertIsNone(complete(too_many, too_many))

    def test_never_return_partial_data_for_disappearance_replacement_growth_or_unsafe_entry(self):
        a, b = Entry('local/a', 1, 64), Entry('agent-2/b', 2, 128)
        original = [a, b]
        for changed in ([a], [a, b, b], [a, replace(b, identity=3)], [a, replace(b, written=2)],
                        [a, replace(b, size=129)], [a, replace(b, key='agent-3/b')],
                        [a, replace(b, safe=False)], [a, b, Entry('link', 5, safe=False, managed=False)]):
            with self.subTest(changed=changed):
                self.assertIsNone(complete(original, changed))
                self.assertIsNone(complete(changed, original))


class RequestCases(unittest.IsolatedAsyncioTestCase):
    async def test_stop_during_scan_and_late_worker_after_timeout(self):
        # Simulate an uncancellable filesystem call with a pending future. State changes and
        # callback ordering are driven by explicit events rather than sleeps or live processes.
        gate = asyncio.Lock()
        active = None
        version = 1
        started = asyncio.Event()
        expiry = asyncio.get_running_loop().create_future()

        async def request(worker):
            nonlocal active
            async with gate:
                if active is not None and not active.done():
                    return 'busy'
                basis = version
                active = worker
                started.set()
            await asyncio.wait((worker, expiry), return_when=asyncio.FIRST_COMPLETED)
            async with gate:
                if expiry.done():
                    return 'expired'
                return worker.result() if basis == version else 'stale'

        for outcome in ('stale', 'expired'):
            started.clear()
            io = asyncio.get_running_loop().create_future()
            reply = asyncio.create_task(request(io))
            await asyncio.wait_for(started.wait(), 1)
            self.assertFalse(gate.locked())
            async with gate:  # Another connection can stop or revoke before disk I/O completes.
                version += 1
            self.assertEqual('busy', await request(io))
            if outcome == 'expired':
                expiry.set_result(True)
            else:
                io.set_result('old summary')
            self.assertEqual(outcome, await asyncio.wait_for(reply, 1))
            if not io.done():
                self.assertEqual('busy', await request(io))
                io.set_result('late summary')
                self.assertEqual('expired', reply.result())
        expiry = asyncio.get_running_loop().create_future()
        fresh = asyncio.get_running_loop().create_future()
        fresh.set_result('fresh summary')
        self.assertEqual('fresh summary', await request(fresh))
        expiry.cancel()


if __name__ == '__main__':
    unittest.main()
