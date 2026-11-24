-- Atlas's graph model in PostgreSQL (Chapter 9, Listing 9.8). PostgresGraphStore.EnsureSchemaAsync runs this file;
-- every statement creates only what is missing.

CREATE TABLE IF NOT EXISTS documents (
    id           text PRIMARY KEY,                    -- DOC-ADR-0023
    title        text NOT NULL,
    source_date  date,
    acl_group    text NOT NULL,
    content_hash text NOT NULL,
    format       text NOT NULL,
    source_path  text NOT NULL
);

CREATE TABLE IF NOT EXISTS text_units (
    id              text PRIMARY KEY,                 -- 16 hex characters
    document_id     text NOT NULL REFERENCES documents (id) ON DELETE CASCADE,
    chunk_index     int  NOT NULL,
    text            text NOT NULL,
    section_paths   text[] NOT NULL,
    first_page      int,
    last_page       int,
    acl_group       text NOT NULL,
    chunker_version text NOT NULL,
    content_hash    text NOT NULL,
    token_count     int  NOT NULL,
    overlap_tokens  int  NOT NULL
);

CREATE TABLE IF NOT EXISTS entities (
    id          text PRIMARY KEY,                     -- service:route-optimizer
    name        text NOT NULL,
    type        text NOT NULL,
    description text NOT NULL,
    degree      int  NOT NULL,
    acl_groups  text[] NOT NULL,
    flags       text[] NOT NULL
);

CREATE TABLE IF NOT EXISTS mentions (
    text_unit_id text NOT NULL REFERENCES text_units (id) ON DELETE CASCADE,
    entity_id    text NOT NULL REFERENCES entities (id),
    PRIMARY KEY (text_unit_id, entity_id)
);

CREATE TABLE IF NOT EXISTS relationships (
    source_id     text NOT NULL REFERENCES entities (id),
    target_id     text NOT NULL REFERENCES entities (id),
    kind          text NOT NULL DEFAULT '',
    description   text NOT NULL,
    weight        double precision NOT NULL,
    text_unit_ids text[] NOT NULL,
    valid_from    date,
    valid_to      date,
    PRIMARY KEY (source_id, target_id, kind)
);

CREATE INDEX IF NOT EXISTS mentions_entity      ON mentions (entity_id);
CREATE INDEX IF NOT EXISTS relationships_target ON relationships (target_id);
CREATE INDEX IF NOT EXISTS text_units_document  ON text_units (document_id);

-- Chapter 11, Listing 11.10: communities and memberships. PARENT_OF is the parent_id foreign key.
CREATE TABLE IF NOT EXISTS communities (
    id        text PRIMARY KEY,
    level     int  NOT NULL CHECK (level >= 0),
    parent_id text REFERENCES communities (id) ON DELETE CASCADE,
    size      int  NOT NULL
);

CREATE TABLE IF NOT EXISTS community_members (
    community_id text NOT NULL REFERENCES communities (id) ON DELETE CASCADE,
    entity_id    text NOT NULL REFERENCES entities (id)    ON DELETE CASCADE,
    PRIMARY KEY (community_id, entity_id)
);

CREATE INDEX IF NOT EXISTS community_members_entity ON community_members (entity_id);

-- Chapter 12, Listing 12.7: community reports. The embedding column needs pgvector, which vectors.sql also enables.
CREATE EXTENSION IF NOT EXISTS vector;

CREATE TABLE IF NOT EXISTS community_reports (
    community_id         text PRIMARY KEY,      -- no foreign key: reports outlive a re-cluster
    level                int NOT NULL,
    findings             jsonb NOT NULL,
    source_document_ids  text[] NOT NULL,
    acl_groups           text[] NOT NULL,
    flags                text[] NOT NULL,
    title                text NOT NULL,
    summary              text NOT NULL,
    impact               double precision NOT NULL,
    impact_explanation   text NOT NULL,
    membership_hash      text NOT NULL,
    prompt_version       text NOT NULL,
    embedding_space      text,
    embedding_input_hash text,
    embedding            vector(768)            -- filled by Chapter 10's batcher in 12.5
);

-- Chapter 17, Listing 17.3: the keyword leg's stored tsvector and its GIN index. The staging tables copy the column
-- as a plain one, and the upserts name their columns, so the generated value is always computed here.
ALTER TABLE text_units
  ADD COLUMN IF NOT EXISTS search tsvector
  GENERATED ALWAYS AS (to_tsvector('english', text)) STORED;
CREATE INDEX IF NOT EXISTS text_units_search ON text_units USING gin (search);

-- Chapter 20: relationship access groups (the union of their text units' groups) and the scoped variants that
-- eng-all callers read for mixed entities and relationships.
ALTER TABLE relationships ADD COLUMN IF NOT EXISTS acl_groups text[] NOT NULL DEFAULT '{}';
ALTER TABLE relationships ADD COLUMN IF NOT EXISTS scoped_description text;
ALTER TABLE entities      ADD COLUMN IF NOT EXISTS scoped_description text;

-- Chapter 20: the scoped weight of mixed relationships, and a mixed community's eng-all report variant.
ALTER TABLE relationships     ADD COLUMN IF NOT EXISTS scoped_weight double precision;
ALTER TABLE community_reports ADD COLUMN IF NOT EXISTS scoped_variant jsonb;
