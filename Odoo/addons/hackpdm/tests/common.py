"""Helpers shared by server test cases: RPC boundary, factories, checkout, commit, and assertions."""
import base64
from contextlib import nullcontext

from odoo.tests import TransactionCase
from odoo.tools import mute_logger

TINY_PNG_B64 = (
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2f8AAAAASUVORK5CYII="
)


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode()


def _rec_id(obj):
    return obj.id if hasattr(obj, "id") else obj


class HackpdmCase(TransactionCase):
    """Base for hackpdm server tests. Subclasses set ``cls.node`` and optionally ``cls.folder``."""

    commit_name = "test commit"
    mute_commits = False

    @classmethod
    def _create_user(cls, name, login, group_xmlids="hackpdm.group_pdm_user"):
        xmlids = [group_xmlids] if isinstance(group_xmlids, str) else list(group_xmlids)
        group_ids = [gid for xid in xmlids for gid in cls.env.ref(xid).ids]
        return cls.env["res.users"].with_context(no_reset_password=True).create({
            "name": name, "login": login, "groups_id": [(6, 0, group_ids)],
        })

    @classmethod
    def _create_viewer(cls, login, name="Viewer"):
        return cls._create_user(name, login, "hackpdm.group_pdm_viewer")

    @classmethod
    def _create_pdm_admin(cls, login, name="PDM Admin"):
        return cls._create_user(name, login, ("base.group_user", "hackpdm.group_pdm_admin"))

    @classmethod
    def _model(cls, name, user=None):
        model = cls.env[name]
        return model.with_user(user) if user else model

    @classmethod
    def _make_dir(cls, name, parent=None, user=None, **extra):
        vals = {"name": name, **extra}
        if parent is not None:
            vals["parent_id"] = _rec_id(parent)
        return cls._model("hp.directory", user).create(vals)

    @classmethod
    def _make_entry(cls, name, folder=None, user=None, **extra):
        vals = {"name": name, "dir_id": _rec_id(cls.folder if folder is None else folder), **extra}
        return cls._model("hp.entry", user).create(vals)

    @classmethod
    def _make_version(cls, entry, data=None, user=None, node=None, **extra):
        vals = {"entry_id": _rec_id(entry), **extra}
        if data is not None:
            vals["file_contents"] = b64(data) if isinstance(data, bytes) else data
        if node is not None:
            vals["node_id"] = _rec_id(node)
        return cls._model("hp.version", user).create(vals)

    @classmethod
    def _make_file(cls, name, data=b"v1", folder=None, user=None, node=None, entry_extra=None, ver_extra=None):
        entry = cls._make_entry(name, folder=folder, user=user, **(entry_extra or {}))
        return entry, cls._make_version(entry, data=data, user=user, node=node, **(ver_extra or {}))

    def _find_entry(self, name, folder=None, **kwargs):
        dom = [("name", "=", name), ("dir_id", "=", _rec_id(self.folder if folder is None else folder))]
        return self.env["hp.entry"].search(dom, **kwargs)

    def _next_rpc(self):
        self.env.flush_all()
        self.env.invalidate_all()

    def _checkout(self, user, version):
        self._model("hp.version", user).checkout_entry(version.id, self.node.id)
        self._next_rpc()

    def _commit(self, user, name=None):
        return self._model("hp.pdm.commit", user).create({"name": name or self.commit_name, "node_by": self.node.id})

    def _stage(self, user, commit, model, payload, committing=None):
        return self._model("hp.record.staged", user).create({
            "commit_id": commit.id,
            "committing_id": (committing or commit).id,
            "target_model": model,
            "payload": payload,
        })

    def _stage_new_file(
        self, user, commit, name, folder=None, *, data=None, upload_id=None, entry_extra=None, ver_extra=None
    ):
        dir_id = _rec_id(self.folder if folder is None else folder)
        e_vals = {"name": name, "deleted": False, "dir_id": dir_id, **(entry_extra or {})}
        e_row = self._stage(user, commit, "hp.entry", e_vals)
        v_vals = {"name": name, "dir_id": dir_id, "entry_id": e_row.id, "node_id": self.node.id, **(ver_extra or {})}
        if upload_id is not None:
            v_vals["upload_id"] = upload_id
        elif data is not None:
            v_vals["file_contents"] = b64(data) if isinstance(data, bytes) else data
        return e_row, self._stage(user, commit, "hp.version", v_vals)

    def _existing_version_payload(self, entry, data=b"changed", **extra):
        payload = {"__internal__existing": True, "name": entry.name, "entry_id": entry.id, "node_id": self.node.id}
        if data is not None:
            payload["file_contents"] = b64(data) if isinstance(data, bytes) else data
        payload.update(extra)
        return payload

    def _run_commit(self, user, commit, *, mute=None):
        self._next_rpc()
        should_mute = self.mute_commits if mute is None else mute
        with mute_logger("root") if should_mute else nullcontext():
            result = self._model("hp.pdm.commit", user).start_commit([commit.id])
        self._next_rpc()
        return result[0]

    def _commit_staged(self, user, *rows, mute=None, name=None):
        commit = self._commit(user, name=name)
        for model_name, payload in rows:
            self._stage(user, commit, model_name, payload)
        return commit, self._run_commit(user, commit, mute=mute)

    def _commit_new_file(
        self, user, name, folder=None, *, data=None, upload_id=None, entry_extra=None, ver_extra=None,
        commit_name=None, mute=None,
    ):
        commit = self._commit(user, name=commit_name)
        self._stage_new_file(
            user, commit, name, folder=folder, data=data, upload_id=upload_id,
            entry_extra=entry_extra, ver_extra=ver_extra,
        )
        return commit, self._run_commit(user, commit, mute=mute)

    def _assert_commit_ok(self, res):
        self.assertTrue(res["committed"], res.get("message_exception"))
        self.assertFalse(res["errored"])

    def _assert_commit_err(self, res, substr=None, msg=None):
        self.assertTrue(res["errored"], msg)
        self.assertFalse(res["committed"], msg)
        if substr is not None:
            self.assertIn(substr, res["message_exception"])

    def _assert_attrs(self, obj, expected):
        for attr, val in expected.items():
            self.assertEqual(getattr(obj, attr), val, attr)

    def _assert_items(self, mapping, expected):
        for key, val in expected.items():
            self.assertEqual(mapping[key], val, key)

    def _assert_falsy_attrs(self, obj, *attrs):
        for attr in attrs:
            self.assertFalse(getattr(obj, attr), attr)

    def _assert_raises_all(self, exc_type, cases, fn=None):
        for case in cases:
            with self.assertRaises(exc_type, msg=repr(case)):
                if fn:
                    fn(case)
                else:
                    case()

    def _assert_args_rejected(self, exc_type, specs):
        for fn, arg_sets in specs:
            self._assert_raises_all(exc_type, arg_sets, lambda args, f=fn: f(*args))

    def _assert_create_write_rejected(self, exc_type, model, rec, base_vals, field, bad_values):
        for bad in bad_values:
            with self.assertRaises(exc_type, msg=f"create {field}={bad!r}"):
                model.create({**base_vals, field: bad})
            with self.assertRaises(exc_type, msg=f"write {field}={bad!r}"):
                rec.write({field: bad})
