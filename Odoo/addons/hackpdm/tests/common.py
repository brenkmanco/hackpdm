"""Helpers shared by the server test cases: the RPC boundary, checkout, commit, staging and user setup."""
import base64

from odoo.tests import TransactionCase


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode()


class HackpdmCase(TransactionCase):
    """Base for the test cases. A subclass sets ``cls.node`` (the computer that checks out and commits)."""

    commit_name = "test commit"

    @classmethod
    def _create_user(cls, name, login, group_xmlid="hackpdm.group_pdm_user"):
        return cls.env["res.users"].with_context(no_reset_password=True).create(
            {"name": name, "login": login, "groups_id": [(6, 0, cls.env.ref(group_xmlid).ids)]})

    def _next_rpc(self):
        # each client call is its own transaction: write everything, then read back from the database
        self.env.flush_all()
        self.env.invalidate_all()

    def _checkout(self, user, version):
        self.env["hp.version"].with_user(user).checkout_entry(version.id, self.node.id)
        self._next_rpc()

    def _commit(self, user):
        return self.env["hp.pdm.commit"].with_user(user).create({"name": self.commit_name, "node_by": self.node.id})

    def _stage(self, user, commit, model, payload, committing=None):
        """One hp.record.staged row, as HpBaseModelTransport.PreStageRec builds it."""
        return self.env["hp.record.staged"].with_user(user).create({
            "commit_id": commit.id, "committing_id": (committing or commit).id,
            "target_model": model, "payload": payload})
