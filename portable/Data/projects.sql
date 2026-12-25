CREATE TABLE public.projects (
    id uuid PRIMARY KEY,
    document jsonb NOT NULL,
    CHECK (jsonb_typeof(document) = 'object' AND document ? 'id' AND (document->>'id')::uuid = id)
);
CREATE TABLE public.storage_migrations (name text PRIMARY KEY);
