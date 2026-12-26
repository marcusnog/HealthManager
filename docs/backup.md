# Backup da produção

O backup do banco, dos documentos e das chaves dos convites é feito no servidor, por um agendamento diário que não faz parte deste repositório. Os arquivos contêm dados de pacientes: não os copie para discos sem criptografia nem para o repositório.

Antes de ligar a cobrança, confirme no servidor que a última execução terminou com sucesso, que os hashes conferem e que o backup restaura.

## Testar a restauração

Use um PostgreSQL temporário, sem rede e em memória, nunca o banco de produção:

```bash
docker run -d --name hm-restore --network none --tmpfs /var/lib/postgresql/data \
  -e POSTGRES_HOST_AUTH_METHOD=trust postgres:17-alpine
sleep 10
docker exec hm-restore createdb -U postgres r
docker exec -i hm-restore pg_restore -U postgres -d r --no-owner --no-privileges --exit-on-error < "$DUMP"
docker exec hm-restore psql -U postgres -d r -Atc 'select count(*) from "__EFMigrationsHistory"'
docker rm -f hm-restore
```

`DUMP` é o caminho do arquivo `.dump` mais recente. Compare as contagens com as da produção.

Em 25/12/2026 o dump do dia foi restaurado assim, com as mesmas contagens da produção em tabelas, migrações, usuários e clínicas. O teste não restaurou o arquivo de documentos.
