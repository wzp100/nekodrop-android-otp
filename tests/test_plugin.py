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
        data = tempfile.TemporaryDirectory()
        self.addCleanup(data.cleanup)
        self.data = Path(data.name)
        (self.data / "options.json").write_text('{"hfp":false}')
        self.worker = subprocess.Popen([self.exe, "--data", data.name], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                       stderr=subprocess.PIPE, text=True, encoding="utf-8")
        self.out = queue.Queue()
        self.pump = threading.Thread(target=self.read_calls, daemon=True)
        self.pump.start()
        self.seq = 0
        self.conn = 17
        self.events = False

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
                self.assertIn(json.loads(line)["call"], {"rfcomm_close", "set_page", "bluetooth_info", "set_bar"})
        finally:
            if self.worker.poll() is None:
                self.worker.kill()
            self.worker.communicate()

    def send(self, action, **args):
        self.worker.stdin.write(json.dumps({"do": action, **args}) + "\n")
        self.worker.stdin.flush()

    def expect(self, name, timeout=3):
        while True:
            call = json.loads(self.out.get(timeout=timeout))
            if call["call"] == "set_page":
                page = call["page"]
                self.assertEqual(page["schema"], "nekopage/1")
                self.assertLessEqual(len(json.dumps(page).encode()), 65536)
                ids = [b["id"] for section in page["sections"] for row in section["rows"] for b in row.get("buttons", [])]
                ids.extend(row["id"] for section in page["sections"] for row in section["rows"] if "id" in row)
                self.assertEqual(len(ids), len(set(ids)))
                for private in ("PRIVATE", "246810", "123456", "019283"):
                    self.assertNotIn(private, json.dumps(page))
                if name != "set_page":
                    continue
            if call["call"] == "bluetooth_info" and name != "bluetooth_info":
                self.send("reply", seq=call["seq"], ok=True, on=False)
                continue
            if call["call"] == "rfcomm_listen" and not self.events:
                self.send("reply", seq=call["seq"], ok=False, error="unavailable")
                continue
            break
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
        if self.events:
            self.assertEqual(self.expect("rfcomm_listen")["service"], SERVICE.replace("1132", "1133"))
            self.reply(server=52)
            self.exchange(0x82, b"x-bt/MAP-NotificationRegistration\0",
                          packet(0xA0 if self.events == "allow" else 0xC3))
            if self.events != "allow":
                self.assertEqual(self.expect("rfcomm_close")["server"], 52)
        bar = self.expect("set_bar")
        self.assertEqual(bar["tone"], "ok")
        self.assertEqual(bar["actions"][0]["id"], "check")

    def check_one(self, page, index, *handles):
        row = page["sections"][0]["rows"][index]
        self.send("ui_action", source="page", route=page["route"], id=row["buttons"][0]["id"])
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing(*handles))

    def check(self, *handles):
        self.send("ui_action", source="bar", id="check")
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing(*handles))

    def message(self, handle, text, kind="SMS_GSM"):
        self.exchange(0x83, (handle + "\0").encode("utf-16-be"), body(sms(text, kind)))

    def test_permissions_and_unconfigured_phone(self):
        self.assertEqual(set(MANIFEST["permissions"]), {"bluetooth", "clipboard", "ui-bar", "notify"})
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

    def mns(self, request, response):
        self.send("rfcomm_data", conn=60, data=request.hex())
        ack = self.expect("rfcomm_send")
        self.assertEqual(ack["conn"], 60)
        self.assertEqual(bytes.fromhex(ack["data"]), response)
        self.reply()

    def test_incoming_events_no_timer_and_recovery(self):
        self.events = "allow"
        self.begin()
        self.baseline("01")
        self.send("rfcomm_opened", server=52, conn=59, address="12:34:56:78:9A:BE")
        self.assertEqual(self.expect("rfcomm_close")["conn"], 59)
        self.send("rfcomm_opened", server=52, conn=60, address=ADDRESS)
        target = bytes.fromhex("bb582b41420c11dbb0de0800200c9a66")
        self.mns(packet(0x80, b"\x10\0\x20\0" + packet(0x46, target)),
                 packet(0xA0, bytes.fromhex("10002000cb00000001") + packet(0x4A, target)))
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("01"))
        self.assertIn("事件监听", self.expect("set_bar")["text"])
        self.expect("set_page")
        data = b'<MAP-event-report version="1.0"><event type="NewMessage" handle="02" msg_type="SMS_GSM" folder="telecom/msg/inbox"/></MAP-event-report>'
        headers = packet(0x42, b"x-bt/MAP-event-report\0")
        for skip in [data.replace(b"SMS_GSM", b"EMAIL"), data.replace(b"inbox", b"sent"),
                     data.replace(b"NewMessage", b"MessageDeleted")]:
            self.mns(packet(0x82, headers + packet(0x49, skip)), packet(0xA0))
        with self.assertRaises(queue.Empty):
            self.out.get(timeout=11)
        self.mns(packet(0x02, headers + packet(0x48, data[:40])), packet(0x90))
        self.mns(packet(0x82, packet(0x49, data[40:])), packet(0xA0))
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("02", "01"))
        self.message("02", "PRIVATE OTP 123456")
        self.assertEqual(self.expect("clipboard")["text"], "123456")
        self.reply()
        self.assertIn("已复制", self.expect("set_bar")["text"])
        self.send("rfcomm_closed", conn=60)
        self.assertEqual(self.expect("rfcomm_close")["conn"], 60)
        self.assertIn("10 秒", self.expect("set_bar")["text"])
        self.exchange(0x83, b"x-bt/MAP-msg-listing", listing("02", "01"))

    def test_rejected_registration_leaves_map_usable(self):
        self.events = "decline"
        self.begin()
        self.baseline()
        self.check("a1")
        self.message("a1", "OTP 019283")
        self.assertEqual(self.expect("clipboard")["text"], "019283")

    def test_page_test_and_stale_route(self):
        self.send("config", values={})
        self.expect("set_bar")
        stale = self.expect("set_page")["page"]
        self.expect("bluetooth_info")
        self.reply(on=False)
        page = self.expect("set_page")["page"]
        self.send("ui_action", source="page", route=stale["route"], id="refresh")
        self.send("ui_action", source="page", route=page["route"], id=page["footer"]["id"])
        self.assertEqual(self.expect("clipboard")["text"], "246810")
        self.reply()
        self.assertIn("测试码已复制", self.expect("set_page")["page"]["message"])

    def test_two_devices_and_saved_disconnect(self):
        other = "12:34:56:78:9A:BD"
        saved = self.data / "phones.txt"
        saved.write_text(ADDRESS + "\n" + other + "\n")
        self.begin()
        first = self.seq
        self.expect("set_bar")
        self.assertEqual(self.expect("rfcomm_connect")["address"], other)
        second = self.seq
        self.expect("bluetooth_info")
        self.reply(on=False)
        page = self.expect("set_page")["page"]
        rows = page["sections"][0]["rows"]
        self.assertIn(ADDRESS, rows[0]["hint"])
        self.assertIn(other, rows[1]["hint"])
        self.send("ui_action", source="page", route=page["route"], id=rows[1]["buttons"][0]["id"])
        self.expect("set_bar")
        self.assertEqual(saved.read_text().splitlines(), [ADDRESS])
        self.send("reply", seq=second, ok=True, conn=22)
        self.assertEqual(self.expect("rfcomm_close")["conn"], 22)
        self.seq = first
        self.baseline()
        self.check("02")
        self.message("02", "OTP 019283")
        self.assertEqual(self.expect("clipboard")["text"], "019283")

    def test_two_simultaneous_inboxes_and_shared_dedup(self):
        other = "12:34:56:78:9A:BD"
        (self.data / "phones.txt").write_text(ADDRESS + "\n" + other + "\n")
        self.begin()
        first = self.seq
        self.expect("set_bar")
        self.assertEqual(self.expect("rfcomm_connect")["address"], other)
        second = self.seq
        self.expect("bluetooth_info")
        self.reply(on=False)
        self.expect("set_page")
        self.seq = first
        self.baseline("01")
        self.conn = 26
        self.seq = second
        self.baseline("01")
        page = self.expect("set_page")["page"]
        self.check_one(page, 1, "02", "01")
        self.message("02", "OTP 123456")
        self.assertEqual(self.expect("clipboard")["text"], "123456")
        self.reply()
        self.assertIn("已复制", self.expect("set_bar")["text"])
        page = self.expect("set_page")["page"]
        self.conn = 17
        self.check_one(page, 0, "02", "01")
        self.message("02", "OTP 123456")
        self.check_one(page, 0, "03", "02", "01")
        self.message("03", "OTP 019283")
        self.assertEqual(self.expect("clipboard")["text"], "019283")

    def test_explicit_disconnect_overrides_legacy_config(self):
        (self.data / "phones.txt").write_bytes(b"")
        self.send("config", values={"phone": ADDRESS})
        self.expect("set_bar")
        self.expect("bluetooth_info")
        self.reply(on=False)
        page = self.expect("set_page")["page"]
        self.assertEqual(page["sections"][0]["title"], "已配对的手机")
        button = page["sections"][0]["rows"][1]["buttons"][0]
        self.send("ui_action", source="page", route=page["route"], id=button["id"])
        self.connect()

    def test_hfp_indicator_position_disconnect_and_map_independence(self):
        (self.data / "options.json").unlink()
        self.begin()
        self.baseline("01")
        hfp = self.expect("rfcomm_connect")
        self.assertEqual(hfp["address"], ADDRESS)
        self.assertEqual(hfp["service"], SERVICE.replace("1132", "111f"))
        self.reply(conn=61)
        for request, response in [(b"AT+BRSF=0\r", b"+BRSF: 87"),
                                  (b"AT+CIND=?\r", b'+CIND: ("call",(0,1)),("battchg",(0-5)),("signal",(0-5))'),
                                  (b"AT+CIND?\r", b"+CIND: 0,4,1")]:
            frame = self.expect("rfcomm_send")
            self.assertEqual(frame["conn"], 61)
            self.assertEqual(bytes.fromhex(frame["data"]), request)
            self.reply()
            self.send("rfcomm_data", conn=61, data=response[:5].hex())
            self.send("rfcomm_data", conn=61, data=(response[5:] + b"\r\nOK\r\n").hex())
        self.assertEqual(self.expect("rfcomm_close")["conn"], 61)
        page = self.expect("set_page")["page"]
        hint = page["sections"][0]["rows"][0]["hint"]
        self.assertIn("4/5 格", hint)
        self.assertNotIn("80%", hint)
        self.send("ui_action", source="page", route=page["route"], id="hfp", checked=False)
        self.assertNotIn("4/5 格", self.expect("set_page")["page"]["sections"][0]["rows"][0]["hint"])
        self.check("01")

    def test_hfp_failure_does_not_reconnect_map(self):
        (self.data / "options.json").unlink()
        self.begin()
        self.baseline()
        self.expect("rfcomm_connect")
        self.reply(ok=False, error="unavailable")
        self.assertIn("电量 未知", self.expect("set_page")["page"]["sections"][0]["rows"][0]["hint"])
        self.check("01")
        self.message("01", "OTP 123456")
        self.assertEqual(self.expect("clipboard")["text"], "123456")

    def test_mask_waits_for_explicit_copy_and_persists_no_code(self):
        self.begin()
        self.baseline()
        page = self.expect("set_page")["page"]
        self.send("ui_action", source="page", route=page["route"], id="mask", checked=True)
        page = self.expect("set_page")["page"]
        controls = {row["id"]: row for section in page["sections"] for row in section["rows"] if "id" in row}
        self.assertTrue(controls["mask"]["checked"])
        self.assertFalse(controls["autoCopy"]["checked"])
        self.assertTrue(controls["autoCopy"]["disabled"])
        self.check("01")
        self.message("01", "PRIVATE OTP 123456")
        notice = self.expect("notify")
        self.assertIn("1****6", notice["title"])
        self.assertNotIn("123456", json.dumps(notice))
        self.reply()
        self.expect("set_bar")
        current = self.expect("set_page")["page"]
        self.assertEqual(current["sections"][0]["rows"][0]["buttons"][0]["id"], "copy")
        options = (self.data / "options.json").read_text()
        self.assertTrue(json.loads(options)["mask"])
        self.assertNotIn("123456", options)
        self.send("ui_action", source="page", route=page["route"], id="copy")
        self.send("ui_action", source="page", route=current["route"], id="copy")
        self.assertEqual(self.expect("clipboard")["text"], "123456")
        self.reply()
        self.assertIn("已复制", self.expect("set_page")["page"]["message"])

    def test_auto_copy_off_blocks_test_clipboard(self):
        (self.data / "options.json").write_text('{"autoCopy":false}')
        self.send("config", values={})
        self.expect("set_bar")
        self.expect("bluetooth_info")
        self.reply(on=False)
        page = self.expect("set_page")["page"]
        self.send("ui_action", source="page", route=page["route"], id="test")
        self.assertNotIn("246810", json.dumps(self.expect("notify")))
        self.reply()
        self.assertIn("手动复制", self.expect("set_page")["page"]["message"])

    def test_mask_min_and_max_length_no_plaintext_on_test(self):
        (self.data / "options.json").write_text('{"mask":true,"hfp":false}')
        self.begin()
        self.baseline("01")
        for handle, code, hidden in [("02", "1234", "1**4"), ("03", "12345678", "1******8")]:
            self.check(handle, "01")
            self.message(handle, "OTP " + code)
            notice = self.expect("notify")
            self.assertIn(hidden, notice["title"])
            self.assertNotIn(code, json.dumps(notice))
            self.reply()
            self.expect("set_bar")
            page = self.expect("set_page")["page"]
            self.assertIn(hidden, page["sections"][0]["rows"][0]["title"])
            if handle == "02":
                self.expect("set_bar", timeout=5)
        self.send("ui_action", source="page", route=page["route"], id="test")
        notice = self.expect("notify")
        self.assertIn("2****0", notice["title"])
        self.assertNotIn("246810", json.dumps(notice))
        self.reply()
        self.expect("set_page")

if __name__ == "__main__":
    unittest.main(verbosity=2)
