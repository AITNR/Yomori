"""Deterministic examples for confirm-idle. No IPC or OS actions.

A, B, etc. stand for distinct non-empty GUIDs. Time is in milliseconds.
This is the proposed protocol model, not an execution of the C# implementation.
"""
from dataclasses import dataclass, replace
from pathlib import Path
import unittest


SRC = Path(__file__).resolve().parents[2] / 'src'
TIMEOUT = 850
LIFETIME = 2500


@dataclass(frozen=True)
class Page:
    request: str
    epoch: int = 1
    sequence: int = 17
    revision: int = 3
    day: int = 1
    scope: str = 'daily'
    version: str = 'v1'
    more: bool = False
    reply: str | None = None  # None models a successful echo of request.
    error: bool = False

    def verify(self):
        if not self.request or self.error or self.reply not in (None, self.request):
            raise ValueError('invalid reply')

    def calendar(self):
        return self.revision, self.day, self.scope, self.version


def read(*pages):
    """Only the header of the successful attempt is relevant to this check."""
    replies = iter(pages)
    for _ in range(3):
        first = page = next(replies)
        first.verify()
        while page.more:
            page = next(replies)
            page.verify()
            if page.epoch != first.epoch:
                raise ValueError('epoch changed')
            if page.calendar() != first.calendar():
                break
        else:
            return first
    raise ValueError('no stable read')


@dataclass(frozen=True)
class Proof:
    epoch: int
    batch: str
    instance: str


def proofs(first, *batches, protected=False):
    if protected:
        return []
    return [Proof(first.epoch, batch, first.request) for batch in dict.fromkeys(batches) if batch]


@dataclass(frozen=True)
class Observation:
    created: int
    batch: str | None
    first: str
    observed: int
    confirmed: int | None = None


class Host:
    """Only the proof gate for live desktop peers, not headless exit or power policy."""
    def __init__(self, *, legacy=False):
        self.legacy = legacy
        self.created = {1: 100, 2: 200}
        self.views = {}

    def observe(self, first, now, peer=1):
        self.views[peer] = Observation(self.created[peer], 'same', first.request, now)

    def veto(self, peer=1):
        self.views[peer] = replace(self.views[peer], batch=None, confirmed=None)

    def confirm(self, proof, now, peer=1):
        if proof.epoch != 1:
            return 'resync'
        if (self.legacy and proof.instance) or (not self.legacy and not proof.instance):
            return 'invalid'
        view = self.views.get(peer)
        if (not view or view.batch != proof.batch or now - view.observed >= LIFETIME
                or (not self.legacy and proof.instance != view.first)):
            return 'stale'
        if view.created != self.created.get(peer):
            return 'denied'
        self.views[peer] = replace(view, confirmed=view.observed)
        return 'ok'

    def ready(self, now):
        return bool(self.views) and all(
            view.created == self.created.get(peer) and view.batch == 'same'
            and view.confirmed is not None and now - view.confirmed < LIFETIME
            for peer, view in self.views.items())


class IdleObservation(unittest.TestCase):
    def test_late_first_proof_after_same_cursor_reconnect(self):
        a, b = Page('A'), Page('B')
        self.assertEqual((a.epoch, a.sequence), (b.epoch, b.sequence))
        for legacy in (True, False):
            with self.subTest(legacy=legacy):
                host = Host(legacy=legacy)
                host.observe(a, 0)
                delayed = Proof(a.epoch, 'same', '' if legacy else a.request)
                host.observe(b, TIMEOUT + 1)
                self.assertFalse(host.ready(TIMEOUT + 1))
                verdict = host.confirm(delayed, TIMEOUT + 2)
                self.assertEqual(verdict, 'ok' if legacy else 'stale')
                # A expired. The old wire grants it B's timestamp even though
                # B never confirmed (e.g. a separate read-only snapshot query).
                self.assertEqual(host.ready(LIFETIME), legacy)

    def test_veto_then_reread_cannot_revive_with_old_proof(self):
        host = Host()
        a, b = Page('A'), Page('B')
        host.observe(a, 0)
        old, = proofs(a, 'same')
        host.veto()
        self.assertEqual(host.confirm(old, 1), 'stale')
        host.observe(b, 2)
        self.assertEqual(host.confirm(old, 3), 'stale')
        self.assertFalse(host.ready(4))
        current, = proofs(b, 'same')
        self.assertEqual(host.confirm(current, 5), 'ok')
        self.assertTrue(host.ready(6))

    def test_two_valid_same_batch_reads_and_out_of_order_duplicate(self):
        host = Host()
        a, b = Page('A'), Page('B')
        first, = proofs(a, 'same', 'same')
        second, = proofs(b, 'same', 'same')
        self.assertNotEqual(first, second)
        host.observe(a, 0)
        self.assertEqual(host.confirm(first, 1), 'ok')
        host.observe(b, 2)
        self.assertFalse(host.ready(2))
        self.assertEqual(host.confirm(second, 3), 'ok')
        before = host.views.copy()
        self.assertEqual(host.confirm(first, 4), 'stale')
        self.assertEqual(host.confirm(second, LIFETIME + 1), 'ok')
        self.assertEqual(before, host.views)
        self.assertFalse(host.ready(LIFETIME + 2))
        self.assertEqual(host.confirm(second, LIFETIME + 2), 'stale')

    def test_unconfirmed_and_wrong_proofs_never_write(self):
        host = Host()
        first = read(Page('A'))
        valid, = proofs(first, 'same')
        self.assertEqual(host.confirm(valid, 0), 'stale')
        host.observe(first, 0)
        self.assertEqual(proofs(first, 'same', protected=True), [])
        self.assertEqual(proofs(first, None, ''), [])
        before = host.views.copy()
        for change, result in [({'instance': ''}, 'invalid'), ({'instance': 'wrong'}, 'stale'),
                               ({'batch': 'other'}, 'stale'), ({'epoch': 2}, 'resync')]:
            self.assertEqual(host.confirm(replace(valid, **change), 1), result)
        self.assertEqual(before, host.views)
        self.assertFalse(host.ready(2))
        legacy = Host(legacy=True)
        legacy.observe(first, 0)
        self.assertEqual(legacy.confirm(valid, 1), 'invalid')

    def test_other_peer_and_pid_reuse(self):
        host = Host()
        a, b = Page('A'), Page('B')
        host.observe(a, 0, peer=1)
        host.observe(b, 0, peer=2)
        first, = proofs(a, 'same')
        second, = proofs(b, 'same')
        self.assertEqual(host.confirm(first, 1, peer=2), 'stale')
        self.assertEqual(host.confirm(first, 1, peer=1), 'ok')
        self.assertFalse(host.ready(1))
        self.assertEqual(host.confirm(second, 2, peer=2), 'ok')
        self.assertTrue(host.ready(2))
        host.created[1] += 1
        self.assertEqual(host.confirm(first, 3, peer=1), 'denied')
        self.assertFalse(host.ready(3))

    def test_retry_preserves_only_the_winning_first_page(self):
        for changed in ({'revision': 4}, {'day': 2}, {'scope': 'other'}, {'version': 'v2'}):
            with self.subTest(changed=changed):
                a, b = Page('A', more=True), Page('B', more=True, **changed)
                header = read(a, Page('A2', **changed), b, Page('B2', sequence=18, **changed))
                self.assertEqual((header.request, header.sequence), ('B', 17))
                host = Host()
                host.observe(a, 0)
                host.observe(b, 1)
                for wrong in ('A', 'A2', 'B2'):
                    self.assertEqual(host.confirm(Proof(1, 'same', wrong), 2), 'stale')
                proof, = proofs(header, 'same')
                self.assertEqual(host.confirm(proof, 3), 'ok')

    def test_bad_read_has_no_provable_result(self):
        for pages in [(Page(''),), (Page('A', reply='wrong'),), (Page('A', error=True),),
                      (Page('A', more=True), Page('A2', epoch=2)),
                      (Page('A', more=True), Page('A2', reply='wrong')),
                      tuple(p for key in 'ABC' for p in (Page(key, more=True), Page(key + '2', day=2)))]:
            with self.subTest(pages=pages), self.assertRaises(ValueError):
                read(*pages)


class ProductionContract(unittest.TestCase):
    def test_client_pins_verified_header_inside_each_attempt(self):
        client = (SRC / 'Yomori.Client/HostClient.cs').read_text('utf-8-sig')
        self.assertIn('reply.Id != request.Id || reply.Position.Epoch != hello.Epoch', client)
        self.assertIn('(await ReadObservedSnapshotAsync(ct)).View;', client)
        collector = client.split('for (int attempt = 0; attempt < 3; attempt++)', 1)[1].split('public async IAsyncEnumerable', 1)[0]
        markers = ['await SendAsync(new("snapshot")', 'reply.Id == Guid.Empty',
                   'basis.Position.Epoch != reply.Position.Epoch', 'var observation = reply.Id;',
                   'return (basis, observation);', 'Offset: offset', 'page.Position.Epoch != basis.Position.Epoch',
                   'page.Profile?.Version != basis.Profile?.Version) break;', 'return (basis with', '}, observation);']
        offsets = [collector.index(marker) for marker in markers]
        self.assertEqual(offsets, sorted(offsets))
        self.assertEqual(collector.count('observation ='), 1)

    def test_session_passes_local_id_on_attach_and_refresh(self):
        vm = SRC / 'Yomori.App/ViewModels'
        windows = (vm / 'HostSession.Windows.cs').read_text('utf-8-sig')
        self.assertEqual(windows.count('var (view, observation) = await ReadAsync(ct);'), 2)
        self.assertEqual(windows.count('return new(view, observation,'), 2)
        session = (vm / 'HostSession.cs').read_text('utf-8-sig')
        for marker in ('AcceptAsync(attachment.View, attachment.Observation,',
                       'var (view, observation) = await Endpoint.ReadAsync(token);',
                       'AcceptAsync(view, observation,', 'ConfirmIdleAsync(view, observation, token)'):
            self.assertIn(marker, session)
        proof = (vm / 'HostSession.Countdown.cs').read_text('utf-8-sig').split('private sealed partial class Countdown')[0]
        self.assertIn(f'FromMilliseconds({TIMEOUT})', proof)
        self.assertLess(proof.index('observation == Guid.Empty'), proof.index('Instance: observation'))
        self.assertNotIn('Guid.NewGuid()', proof)
        self.assertNotIn('confirm-idle', (vm / 'HostSession.Commands.cs').read_text('utf-8-sig'))

    def test_host_checks_request_not_cursor_before_proof_write(self):
        host = SRC / 'Yomori.Host'
        dispatch = (host / 'HostState.cs').read_text('utf-8-sig')
        self.assertIn('var id = request.Id;', dispatch)
        self.assertIn('if (!webReadOnly && c.Method == "snapshot" && c.Offset == 0) ObserveFrontend(peer, id);', dispatch)
        self.assertEqual(dispatch.count('ObserveFrontend('), 1)
        self.assertLess(dispatch.index('if (request.Epoch != Epoch)'), dispatch.index('return ConfirmIdle(id, c, peer);'))
        shutdown = (host / 'HostState.Shutdown.cs').read_text('utf-8-sig')
        self.assertIn(f'FromMilliseconds({LIFETIME})', shutdown)
        self.assertIn('new(created, PendingBatch, observation, _clock.GetTimestamp(), null)', shutdown)
        confirm = shutdown.split('private Reply ConfirmIdle(', 1)[1].split('private bool FrontendsReady(', 1)[0]
        write = confirm.index('_frontends[peer] = view with { Confirmed = view.Observed };')
        for marker in ('c.Instance == Guid.Empty', 'c != new Command("confirm-idle", Target: c.Target, Instance: c.Instance)',
                       'PendingBatch != c.Target', '_frontends.TryGetValue(peer, out var view)', 'view.Batch != c.Target',
                       'view.Observation != c.Instance', '_clock.GetElapsedTime(view.Observed) >= ProofLifetime',
                       'ReadFrontend(peer) != view.Created'):
            self.assertLess(confirm.index(marker), write)
        self.assertNotIn('Sequence', confirm)
        self.assertEqual(confirm.count('_frontends[peer] ='), 1)


if __name__ == '__main__':
    unittest.main()
