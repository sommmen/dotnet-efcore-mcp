# Troubleshooting

## A query fails because a column or table doesn't exist

Errors such as `Invalid column name 'X'`, `Invalid object name 'T'`, `no such column`,
`no such table`, or `column ... does not exist` usually mean the code was deployed ahead of the
schema. `run_query` and `run_sql_query` append a pointer to this workflow when they see one. All
steps except the last are read-only and work on production connections:

```text
list_migrations    contextName=AppDbContext connectionName=prod [migrationsAssembly=App.Migrations]
                   → pendingMigrations, lastAppliedMigration, unknownAppliedMigrations, hasPendingModelChanges
compare_schema     contextName=AppDbContext connectionName=prod tables=[OrderLines]
                   → notInDatabase[{ table, column, introducedBy, introducedByIsPending }]
describe_migration contextName=AppDbContext migrationId=<introducedBy>
                   → the AddColumn/CreateTable operations the database is missing
generate_migration_script contextName=AppDbContext connectionName=dev
                   fromMigration=<prod's lastAppliedMigration>
                   → preview SQL to hand to whoever deploys schema changes
```

`generate_migration_script` needs `Migrations:Enabled` and a non-production `ReadWrite`
connection, so run it against a development database that has the same migrations assembly.
`introducedBy` absent with `hasPendingModelChanges: true` means the model changed without a
migration (`dotnet ef migrations add` was forgotten). No tool applies migrations. See
[Migration inspection](development/migrations.md) for the full contracts.
