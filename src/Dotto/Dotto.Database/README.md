To add a new migration, run the following from this project:
`dotnet ef migrations add MyMigration -s ../../Dotto.Bot`

## Schema notes

- `SessionHistories` is keyed by `(AuthorId, SessionId)` and stores the serialized conversation as
  `jsonb` with its original `CreatedOn`. A same-author continuation updates `Data` in place with a
  conditional `WHERE CreatedOn = originalCreatedOn` guard; normal writes insert and never overwrite
  another run's row. `SessionHistorySerializer` tolerates PostgreSQL `jsonb` reordering `$type`
  discriminators inside the stored conversation.
- `AiSessionMessages` maps each delivered Discord AI answer message id (primary key) to the
  `(TranscriptOwnerId, TranscriptSessionId)` key of the transcript and work directory it belongs
  to; duplicate message ids are idempotent and mapping writes are best-effort.
