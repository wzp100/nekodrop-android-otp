import json
import queue
import struct
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from zipfile import ZipFile

PACKAGE = Path(sys.argv.pop(1))
MANIFEST = json.loads(Path("plugin.json").read_text(encoding="utf-8"))
ADDRESS = "12:34:56:78:9A:BC"
SERVICE = "00001132-0000-1000-8000-00805f9b34fb"


def packet(op, data=b""):
    return struct.pack(">BH", op, 3 + len(data)) + data


def body(payload, more=False):
    return packet(0x90 if more else 0xA0, packet(0x48 if more else 0x49, payload))


def listing(*handles):
    rows = "".join(f'<msg handle="{h}" type="SMS_GSM"/>' for h in handles)
    return body(f'<MAP-msg-listing>{rows}<msg handle="ed" type="EMAIL"/></MAP-msg-listing>'.encode())


def sms(text, kind="SMS_GSM"):
    return (f"BEGIN:BMSG\r\nTYPE:{kind}\r\nBEGIN:BBODY\r\nBEGIN:MSG\r\n"
            f"{text}\r\nEND:MSG\r\nEND:BBODY\r\nEND:BMSG\r\n").encode()


class PluginTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        stage = tempfile.TemporaryDirectory()
        cls.addClassCleanup(stage.cleanup)
        with ZipFile(PACKAGE) as z:
            program = MANIFEST["entry"]["program"]
            files = ["plugin.json", "LICENSE", "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT", program]
            if sorted(z.namelist()) != sorted(files):
                raise AssertionError("Unexpected files in plugin")
            if json.loads(z.read("plugin.json")) != MANIFEST:
                raise AssertionError("Store and package manifests differ")
            cls.exe = z.extract(program, stage.name)

    def setUp(self):
        self.worker = subprocess.Popen([self.exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                       stderr=subprocess.PIPE, text=True, encoding="utf-8")
        self.out = queue.Queue()
        self.pump = threading.Thread(target=self.read_calls, daemon=True)
        self.pump.start()
        self.seq = 0
        self.conn = 17

    def read_calls(self):
        for line in self.worker.stdout:
            self.out.put(line)

    def tearDown(self):
        try:
            self.send("quit")
            self.assertEqual(self.worker.wait(timeout=2), 0)
            self.pump.join(1)
            self.assertEqual(self.worker.stderr.read(), "")
            for line in list(self.out.queue):
                self.assertEqual(json.loads(line)["call"], "rfcomm_close")
        finally:
            if self.worker.poll() is None:
                self.worker.kill()
            self.worker.communicate()

    def send(self, action, **args):
        self.worker.stdin.write(json.dumps({"do": action, **args}) + "\n")
        self.worker.stdin.flush()

    def expect(self, name, timeout=3):
        line = self.out.get(timeout=timeout)
        call = json.loads(line)
        self.assertEqual(call["call"], name)
        self.assertGreater(call["seq"], self.seq)
        self.seq = call["seq"]
        if name == "set_bar":
            self.assertLessEqual(len(call["text"]), 80)
            for private in ("PRIVATE", ADDRESS, "246810", "123456", "019283"):
                self.assertNotIn(private, call["text"])
        return call

    def reply(self, ok=True, **args):
        self.send("reply", seq=self.seq, ok=ok, **args)

    def begin(self):
        self.send("config", values={"phone": ADDRESS.lower().replace(":", "-")})
        self.send("look", on=False)
        self.connect()

    def connect(self):
        self.expect("set_bar")
        call = self.expect("rfcomm_connect")
        self.assertEqual(call["address"], ADDRESS)
        self.assertEqual(call["service"], SERVICE)

    def exchange(self, op, expected, response, timeout=3):
        call = self.expect("rfcomm_send", timeout)
        self.assertEqual(call["conn"], self.conn)
        wire = bytes.fromhex(call["data"])
        self.assertEqual(wire[0], op)
        self.assertEqual(int.from_bytes(wire[1:3], "big"), len(wire))
        self.assertIn(expected, wire)
        if op != 0x80:
            self.assertIn(bytes.fromhex("cb00000007"), wire)
        self.send("rfcomm_data", conn=self.conn + 1, data="ffff")
        self.send("rfcomm_data", conn=self.conn, data=response[:2].hex())
        self.reply()
        self.send("rfcomm_data", conn=self.conn, data=response[2:].hex())

    def baseline(self, *handles):
        self.reply(conn=self.conn)
        self.expect("set_bar")
        self.exchange(0x80, bytes.fromhex("bb582b40420c11dbb0de0800200c9a66"),
                      packet(0xA0, bytes.fromhex("10002000cb00000007")))
        for folder in ["telecom", "msg"]:
            self.exchange(0x85, folder.encode("utf-16-be"), packet(0xA0))
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing(*handles))
        bar = self.expect("set_bar")
        self.assertEqual(bar["tone"], "ok")
        self.assertEqual(bar["actions"][0]["id"], "check")

    def check(self, *handles):
        self.send("ui_action", source="bar", id="check")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing(*handles))

    def message(self, handle, text, kind="SMS_GSM"):
        self.exchange(0x83, (handle + "\0").encode("utf-16-be"), body(sms(text, kind)))

    def test_permissions_and_unconfigured_phone(self):
        self.assertEqual(set(MANIFEST["permissions"]), {"bluetooth", "clipboard", "ui-bar"})
        self.assertEqual(MANIFEST["settings"][0]["default"], "")
        self.send("config", values={"phone": ""})
        self.assertEqual(self.expect("set_bar")["tone"], "warn")

    def test_invalid_address_never_connects(self):
        self.send("config", values={"phone": "0:123:45:67:89:AB"})
        self.assertEqual(self.expect("set_bar")["tone"], "warn")

    def test_no_bluetooth_permission(self):
        self.begin()
        self.reply(False, error="permission denied")
        self.assertIn("蓝牙", self.expect("set_bar")["text"])

    def test_auto_poll_new_sms_only_split_packets_dedup(self):
        self.begin()
        self.baseline("bc", "cd")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("ab", "bc", "cd"), timeout=14)
        data = sms("PRIVATE 验证码 019283，5 分钟内有效")
        self.exchange(0x83, b"x-bt/message\0", body(data[:58], True))
        self.exchange(0x83, b"", body(data[58:]))
        self.assertEqual(self.expect("clipboard")["text"], "019283")
        self.reply()
        self.assertIn("已复制", self.expect("set_bar")["text"])
        self.send("ui_action", source="bar", id="check")
        self.expect("set_bar")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("aa", "ab", "bc"))
        self.message("aa", "019283 is your OTP", "SMS_CDMA")
        self.check("aa", "ab", "bc", "cd")
        self.check("aa", "ab", "bc", "cd")

    def test_only_newest_match_and_no_private_data(self):
        self.begin()
        self.baseline("01")
        self.check("05", "04", "03", "02", "01")
        self.message("02", "PRIVATE 验证码 123456")
        self.message("03", "246810 is your OTP", "SMS_CDMA")
        self.message("04", "PRIVATE 订单号 000999")
        self.message("05", "PRIVATE 验证码 123456789")
        self.assertEqual(self.expect("clipboard")["text"], "246810")
        self.reply(False, error="permission: clipboard")
        self.expect("rfcomm_close")
        self.assertIn("剪贴板", self.expect("set_bar")["text"])

    def test_non_sms_and_no_match_are_ignored(self):
        self.begin()
        self.baseline()
        self.check("02", "01")
        self.message("01", "PRIVATE OTP 123456", "EMAIL")
        self.message("02", "PRIVATE 快递取件码 123456")
        self.check("02", "01")
        self.check("02", "01")

    def test_busy_clipboard_does_not_poison_dedup(self):
        self.begin()
        self.baseline()
        self.check("01")
        self.message("01", "PRIVATE OTP 123456")
        self.assertEqual(self.expect("clipboard")["text"], "123456")
        self.reply(False, error="busy")
        self.assertEqual(self.expect("set_bar")["tone"], "error")
        self.send("ui_action", source="bar", id="check")
        self.expect("set_bar")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("02", "01"))
        self.message("02", "PRIVATE OTP 123456")
        self.assertEqual(self.expect("clipboard")["text"], "123456")

    def test_reconnect_skips_offline_messages(self):
        self.begin()
        self.baseline("01")
        self.send("rfcomm_closed", conn=self.conn)
        self.expect("rfcomm_close")
        self.assertEqual(self.expect("set_bar")["tone"], "warn")
        self.send("ui_action", source="bar", id="check")
        self.connect()
        self.conn += 1
        self.baseline("02", "01")
        self.check("02", "01")
        self.check("02", "01")

    def test_invalid_xml_disconnects_without_logging_content(self):
        self.begin()
        self.baseline()
        self.send("ui_action", source="bar", id="check")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", body(b'<!DOCTYPE PRIVATE><PRIVATE/>'))
        self.expect("rfcomm_close")
        self.assertEqual(self.expect("set_bar")["tone"], "warn")

    def test_invalid_hex_ends_session(self):
        self.begin()
        self.baseline()
        self.send("rfcomm_data", conn=self.conn, data="bad!")
        self.expect("rfcomm_close")
        self.assertEqual(self.expect("set_bar")["tone"], "warn")

    def test_denied_obex_connect_never_reads_sms(self):
        self.begin()
        self.reply(conn=self.conn)
        self.expect("set_bar")
        self.exchange(0x80, b"", packet(0xC3))
        self.expect("rfcomm_close")
        self.assertIn("消息访问", self.expect("set_bar")["text"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
