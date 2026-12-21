import asyncio
import io
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import yomori_worker as worker


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def test_more_than_32_secrets():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=64 * 1024)
    for index in range(100):
        log.add_secret(f"secret-{index:03d}-value")
    log.write("late secret-099-value and secret-065-value\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    check("secret-099-value" not in output, output)
    check("secret-065-value" not in output, output)
    check("***" in output, output)


def test_short_credentials():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    profile = {
        "plans": {
            "u1": {
                "P": {
                    "token": "7",
                    "secret": "Zq",
                }
            }
        }
    }
    log.add_secrets_from(profile)
    log.write("value=7 pair=Zq done\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    check("7" not in output, output)
    check("Zq" not in output, output)
    check("value=*** pair=***" in output, output)


def test_dynamic_secret_fields_across_scopes():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    log.add_secret_fields({
        "secret_fields": {
            "script": [{"group": "Custom", "field": "TenantCode"}],
            "user": [{"group": "Auth", "field": "OpaqueCred"}],
            "plan": [{"group": "P", "field": "PlanOpaque"}],
        },
    })
    request = {
        "config": {"Custom": {"TenantCode": "tenant-opaque-1", "Visible": "script-visible"}},
        "plans": {
            "u1": {"P": {"PlanOpaque": "plan-opaque-1", "Visible": "plan-visible"}},
        },
    }
    log.add_secrets_from(request)
    snapshot = {
        "u1": {
            "snapshot": {
                "info": {"id": "account-id-1", "name": "One"},
                "Auth": {"OpaqueCred": "account-opaque-1"},
            },
            "plans": {
                "u1": {"P": {"PlanOpaque": "plan-opaque-snapshot"}},
            },
        }
    }
    log.add_secrets_from(snapshot)
    log.write(
        "tenant-opaque-1 account-opaque-1 plan-opaque-1 plan-opaque-snapshot "
        "account-id-1 script-visible plan-visible\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    for secret in (
        "tenant-opaque-1", "account-opaque-1", "plan-opaque-1",
        "plan-opaque-snapshot", "account-id-1",
    ):
        check(secret not in output, (secret, output))
    check("script-visible" in output and "plan-visible" in output, output)


def test_editor_fields_shape():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    log.add_secret_fields({
        "fields": [
            {"section": "script", "group": "G", "field": "Opaque", "secret": True},
            {"section": "account", "group": "H", "field": "Opaque2", "kind": "secret"},
            {"section": "plan", "path": "P.Opaque3", "secret": True},
            {"section": "script", "group": "G", "field": "Visible", "kind": "string"},
        ],
    })
    log.add_secrets_from({
        "config": {"G": {"Opaque": "field-secret-1", "Visible": "field-visible"}},
        "plans": {"u1": {"P": {"Opaque3": "field-secret-3"}}},
    })
    log.add_secrets_from({
        "snapshot": {"H": {"Opaque2": "field-secret-2"}},
    })
    log.write("field-secret-1 field-secret-2 field-secret-3 field-visible\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    for secret in ("field-secret-1", "field-secret-2", "field-secret-3"):
        check(secret not in output, (secret, output))
    check("field-visible" in output, output)


def test_overflow_hides_everything():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    log.MAX_SECRETS = 2
    log.add_secret("overflow-one")
    log.add_secret("overflow-two")
    log.add_secret("overflow-three")
    check(log.overflow, "overflow not detected")
    log.write("plain text overflow-one overflow-three\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    for value in ("plain", "overflow-one", "overflow-two", "overflow-three"):
        check(value not in output, (value, output))
    check("***" in output, output)


def test_redaction_before_line_truncation():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=8192)
    log.add_secret("boundary-credential")
    log.write(("a" * 3990) + "boundary-credential" + ("b" * 100) + "\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    check("boundary-credential" not in output, output)
    check("boundary" not in output, output)
    check("***" in output, output)


def test_bridge_responses_register_dynamic_secrets():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    log.add_secret_fields({
        "secret_fields": {
            "user": [{"group": "Auth", "field": "OpaqueCred"}],
        },
    })

    class Bridge:
        def __init__(self):
            self.reader = "reader"
            self.writer = "writer"

        async def call(self, method, **data):
            return {"snapshot": {"Auth": {"OpaqueCred": "snapshot-secret"}}}

    bridge = worker._bind_log_bridge(Bridge(), log)
    check(bridge.reader == "reader" and bridge.writer == "writer", "bridge attributes lost")
    asyncio.run(bridge.call("try_user", uid="u1"))
    log.write("snapshot-secret\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    check("snapshot-secret" not in output, output)
    check("***" in output, output)

    class SlottedBridge:
        __slots__ = ("reader", "writer")

        def __init__(self):
            self.reader = "reader"
            self.writer = "writer"

        async def call(self, method, **data):
            return {"snapshot": {"Auth": {"OpaqueCred": "slotted-secret"}}}

    slotted = worker._bind_log_bridge(SlottedBridge(), log)
    check(slotted.reader == "reader" and slotted.writer == "writer", "slotted bridge lost")
    asyncio.run(slotted.call("try_user", uid="u2"))
    log.write("slotted-secret\n")
    log.flush()
    output = raw.getvalue().decode("utf8")
    check("slotted-secret" not in output, output)


def test_error_summary_redaction():
    raw = io.BytesIO()
    log = worker._SafeLog(raw, max_bytes=4096)
    opaque_secret = "opaque" + "-error-secret"
    password_secret = "hunter" + "2"
    token_secret = "abc" + "123"
    bearer_secret = "bearer" + "-value-123456"
    prefixed_secret = "sk-" + "test-" + "1234567890"
    hex_secret = "0" * 8 + "a" * 24
    log.add_secret(opaque_secret)
    detail = (
        f"{opaque_secret} password={password_secret} token={token_secret} "
        f"Authorization: Bearer {bearer_secret} {prefixed_secret} {hex_secret} "
        "line2\x00\x7f\x85" + "x" * 400
    )
    summary = worker._error_summary(ValueError(detail), log)
    check(summary.startswith("worker failed: ValueError: "), summary)
    for secret in (
        opaque_secret, password_secret, token_secret, bearer_secret,
        prefixed_secret, hex_secret,
    ):
        check(secret not in summary, (secret, summary))
    check(len(summary) <= 300, len(summary))
    check(
        all(ord(ch) >= 32 and not 127 <= ord(ch) <= 159 for ch in summary),
        repr(summary),
    )
    check("\n" not in summary and "\r" not in summary, repr(summary))

    class BrokenError(Exception):
        def __str__(self):
            raise RuntimeError("broken string")

    check(
        worker._error_summary(BrokenError()) == "worker failed: BrokenError",
        worker._error_summary(BrokenError()),
    )


def test_host_wiring():
    host = Path(__file__).resolve().parents[2] / "src" / "Yomori.App" / "Services" / "MasRunHost.cs"
    source = host.read_text("utf8")
    start = source.index("private static MasSecretRedactor CollectSecrets")
    end = source.index("private string Redact(string value)", start)
    collect = source[start:end]
    check(">= 64" not in collect and "[:64]" not in collect, collect)
    check("MasSecretRedactor.Create" in collect, collect)
    check("RedactNode(supplied)" in source, "history data is not recursively redacted")
    check("_redactor.RedactAndTruncate(title, 200)" in source, "notification title is not truncation-safe")
    check("_redactor.RedactAndTruncate(body, 4000)" in source, "notification body is not truncation-safe")
    check("_redactor.RedactTail(rawLogs, MaxHistoryLog)" in source, "history logs are not redaction-safe")


def main():
    tests = (
        test_more_than_32_secrets,
        test_short_credentials,
        test_dynamic_secret_fields_across_scopes,
        test_editor_fields_shape,
        test_overflow_hides_everything,
        test_redaction_before_line_truncation,
        test_bridge_responses_register_dynamic_secrets,
        test_error_summary_redaction,
        test_host_wiring,
    )
    for test in tests:
        test()
        print("PASS " + test.__name__)
    print("redaction_check passed")


if __name__ == "__main__":
    main()
