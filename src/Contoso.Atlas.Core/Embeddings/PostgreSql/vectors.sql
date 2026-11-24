-- pgvector and the vector columns beside Chapter 9's tables (Chapter 10, Listing 10.6).
-- PostgresVectorIndex.EnsureIndexesAsync runs this file after schema.sql; every statement is idempotent.

CREATE EXTENSION IF NOT EXISTS vector;

ALTER TABLE entities
  ADD COLUMN IF NOT EXISTS embedding vector(768),
  ADD COLUMN IF NOT EXISTS embedding_space text,
  ADD COLUMN IF NOT EXISTS embedding_input_hash text;

ALTER TABLE text_units
  ADD COLUMN IF NOT EXISTS embedding vector(768),
  ADD COLUMN IF NOT EXISTS embedding_space text,
  ADD COLUMN IF NOT EXISTS embedding_input_hash text;

CREATE INDEX IF NOT EXISTS entities_embedding_hnsw
  ON entities USING hnsw (embedding vector_cosine_ops);
CREATE INDEX IF NOT EXISTS text_units_embedding_hnsw
  ON text_units USING hnsw (embedding vector_cosine_ops);

-- Chapter 12: community_reports carries the same three columns in schema.sql (Listing 12.7); same HNSW index.
CREATE INDEX IF NOT EXISTS community_reports_embedding_hnsw
  ON community_reports USING hnsw (embedding vector_cosine_ops);

-- Chapter 20: the scoped descriptions of mixed entities get a second vector, in its own index.
ALTER TABLE entities
  ADD COLUMN IF NOT EXISTS scoped_embedding vector(768),
  ADD COLUMN IF NOT EXISTS scoped_embedding_space text,
  ADD COLUMN IF NOT EXISTS scoped_embedding_input_hash text;
CREATE INDEX IF NOT EXISTS entities_scoped_embedding_hnsw
  ON entities USING hnsw (scoped_embedding vector_cosine_ops);
