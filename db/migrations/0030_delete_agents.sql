-- A program that was revoked can be deleted by its owner: a receipt agent, or a computer with backups. One that still works has to be
-- revoked first. Its statistics go with it (backup_runs by their foreign key); receipt_scans only forget which agent read them.
alter policy agents_delete on app.ocr_agents using (owner_id = app.current_user_id() and revoked_at is not null);

-- The server's own backup program has no owner, so nobody deletes it here.
create policy backup_agents_delete on app.backup_agents for delete to ctrack_app using (owner_id = app.current_user_id() and revoked_at is not null);
grant delete on app.backup_agents to ctrack_app;
