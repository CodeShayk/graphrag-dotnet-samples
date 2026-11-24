-- Chapter 17, Listing 17.7: the read-only role generated queries run under. Run it once as an administrator, then set
-- the password from a secret (ALTER ROLE atlas_query PASSWORD ...) and store the role's connection string as
-- Atlas:Storage:PostgreSql:QueryConnectionString in user-secrets or the environment.
CREATE ROLE atlas_query LOGIN;   -- password set from secrets, never in this file
GRANT USAGE ON SCHEMA public TO atlas_query;
GRANT SELECT ON documents, text_units, entities, mentions, relationships,
                communities, community_members, community_reports TO atlas_query;
ALTER ROLE atlas_query SET default_transaction_read_only = on;
ALTER ROLE atlas_query SET statement_timeout = '5s';
