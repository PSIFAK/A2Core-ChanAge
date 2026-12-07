-- Enable the in-client dev console / GM panel (c.devhelper, F10) for your account.
--
-- Why this works (reverse-engineered from AION2_5.3.2.0.exe):
--   The whole dev console (c.* commands incl. c.devhelper) is gated by one client global
--   byte_14F17259C. It is 0 (off) by default and set by FNetworkStaticsGame::RecvLogin from
--   the 0x3615 Login_RS packet field at client-struct +0x62 — which is the server's
--   GamePackets.LoginCharacters(..., isAdmin:) bool. isAdmin = ClientLobbyAdmin =
--   options.ClientGmPanel (true by default) && LobbyAdmin, and
--   LobbyAdmin = (account has a staff role in auth.account_roles) AND
--                (at least one character has game.characters.staff = true).
--   So you need BOTH rows below, then relog.
--
-- Run against the 'aion' database as a superuser / owner (e.g. psql -U postgres -d aion).
-- Replace the username below with your account's login name.

\set acct_username 'YOUR_ACCOUNT_USERNAME'

-- 0) Find your account id (sanity check).
SELECT account_id, username FROM auth.accounts WHERE username = :'acct_username';

-- 1) Give the account a staff role (gamemaster | moderator | admin; admin = full).
--    set_staff_role() needs an existing admin session, so for the first/bootstrap admin we
--    insert directly (local dev only).
INSERT INTO auth.account_roles (account_id, role)
SELECT account_id, 'admin'
FROM auth.accounts
WHERE username = :'acct_username'
ON CONFLICT DO NOTHING;

-- 2) Flag the account's characters as staff (per-character flag, migration 035).
UPDATE game.characters c
SET staff = true
WHERE c.account_id = (SELECT account_id FROM auth.accounts WHERE username = :'acct_username')
  AND EXISTS (SELECT FROM auth.account_roles r
              WHERE r.account_id = c.account_id AND r.role IN ('gamemaster','moderator','admin'));

-- 3) Verify, then relog the client. c.devhelper / F10 should now open.
SELECT a.username, array_agg(r.role) AS roles,
       bool_or(ch.staff) AS any_staff_char
FROM auth.accounts a
LEFT JOIN auth.account_roles r USING (account_id)
LEFT JOIN game.characters ch USING (account_id)
WHERE a.username = :'acct_username'
GROUP BY a.username;
