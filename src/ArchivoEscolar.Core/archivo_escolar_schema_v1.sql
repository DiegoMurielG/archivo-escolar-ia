-- Archivo Escolar IA - Esquema SQLite v1.0 (revisado)
-- Requiere SQLite 3.37+ (STRICT). Todas las fechas: UTC ISO-8601 (aplicacion).
-- Ejecutar una sola vez al crear la base de datos, en disco local.
PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA busy_timeout = 5000;
PRAGMA user_version = 1;
-- Activar foreign_keys y busy_timeout en CADA apertura de conexion.

BEGIN;
CREATE TABLE schema_migrations (
  version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  description TEXT NOT NULL
) STRICT;
INSERT INTO schema_migrations(version, description) VALUES (1,'Esquema inicial revisado');

CREATE TABLE app_settings (
  key TEXT PRIMARY KEY, value_json TEXT NOT NULL CHECK(json_valid(value_json)),
  updated_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
) STRICT;
-- Configuracion no derivada; workspaces.is_active es la unica fuente para carpeta activa.

CREATE TABLE workspaces (
  id TEXT PRIMARY KEY, name TEXT NOT NULL, root_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
  input_relative_path TEXT NOT NULL DEFAULT 'Por organizar',
  output_relative_path TEXT NOT NULL DEFAULT 'Organizados',
  backup_path TEXT NOT NULL, is_active INTEGER NOT NULL DEFAULT 0 CHECK(is_active IN (0,1)),
  monitoring_enabled INTEGER NOT NULL DEFAULT 0 CHECK(monitoring_enabled IN (0,1)),
  created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  last_scan_at TEXT, CHECK(length(trim(name))>0),
  CHECK(input_relative_path <> output_relative_path)
) STRICT;
CREATE UNIQUE INDEX ux_one_active_workspace ON workspaces(is_active) WHERE is_active=1;

CREATE TABLE folders (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  parent_id TEXT REFERENCES folders(id) ON DELETE RESTRICT,
  relative_path TEXT NOT NULL, role TEXT NOT NULL DEFAULT 'other'
    CHECK(role IN ('root','input','output','category','other')),
  scan_enabled INTEGER NOT NULL DEFAULT 1 CHECK(scan_enabled IN (0,1)),
  last_seen_at TEXT, last_scan_at TEXT, scan_cursor TEXT,
  UNIQUE(workspace_id, relative_path),
  CHECK(relative_path NOT LIKE '/%')
) STRICT;
CREATE INDEX ix_folders_parent ON folders(parent_id);
CREATE INDEX ix_folders_ws_role ON folders(workspace_id,role);

CREATE TABLE category_templates (
  code TEXT PRIMARY KEY, name TEXT NOT NULL, sort_order INTEGER NOT NULL UNIQUE
) STRICT;
INSERT INTO category_templates(code,name,sort_order) VALUES
('planeacion','Planeacion educativa',1),('administracion','Gestion administrativa',2),
('docentes','Personal docente',3),('alumnado','Alumnado',4),
('cte','Consejo Tecnico Escolar',5),('supervision','Supervision escolar',6),
('calendario','Calendarios y actividades',7),('estadisticas','Informes y estadisticas',8),
('plantillas','Plantillas y formatos',9),('revision','Pendientes de revision',10);

CREATE TABLE categories (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  parent_id TEXT REFERENCES categories(id) ON DELETE RESTRICT,
  code TEXT NOT NULL, name TEXT NOT NULL, output_relative_path TEXT,
  sort_order INTEGER NOT NULL DEFAULT 0, enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0,1)),
  UNIQUE(workspace_id,code)
) STRICT;
CREATE INDEX ix_categories_parent ON categories(parent_id);

CREATE TABLE category_rules (
  id TEXT PRIMARY KEY, category_id TEXT NOT NULL REFERENCES categories(id) ON DELETE CASCADE,
  rule_kind TEXT NOT NULL CHECK(rule_kind IN ('filename','extension','keyword','path','metadata')),
  pattern TEXT NOT NULL, weight REAL NOT NULL DEFAULT 1.0 CHECK(weight>=0 AND weight<=10),
  enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0,1))
) STRICT;
CREATE INDEX ix_rules_category ON category_rules(category_id);

-- ID estable por archivo conocido; ruta cambiante. No se guarda el documento binario.
CREATE TABLE files (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  folder_id TEXT NOT NULL REFERENCES folders(id) ON DELETE RESTRICT,
  relative_path TEXT NOT NULL, original_name TEXT NOT NULL, current_name TEXT NOT NULL,
  extension TEXT NOT NULL DEFAULT '', size_bytes INTEGER NOT NULL CHECK(size_bytes>=0),
  fs_created_at TEXT, fs_modified_at TEXT, discovered_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  last_seen_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  state TEXT NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','analyzing','review','organized','missing','error','excluded')),
  current_version_id TEXT REFERENCES file_versions(id) ON DELETE RESTRICT, is_sensitive INTEGER NOT NULL DEFAULT 0 CHECK(is_sensitive IN (0,1)),
  UNIQUE(workspace_id,relative_path)
) STRICT;
CREATE INDEX ix_files_folder_state ON files(folder_id,state);
CREATE INDEX ix_files_ws_state ON files(workspace_id,state);
CREATE INDEX ix_files_version ON files(current_version_id);

-- Version historica por cambio de contenido; hash SHA-256 opcional hasta calcularlo.
CREATE TABLE file_versions (
  id TEXT PRIMARY KEY, file_id TEXT NOT NULL REFERENCES files(id) ON DELETE RESTRICT,
  version_no INTEGER NOT NULL CHECK(version_no>0),
  byte_size INTEGER NOT NULL CHECK(byte_size>=0), fs_modified_at TEXT,
  sha256 TEXT CHECK(sha256 IS NULL OR (length(sha256)=64 AND sha256 NOT GLOB '*[^0-9a-f]*')),
  observed_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  status TEXT NOT NULL DEFAULT 'current' CHECK(status IN ('current','superseded','error')),
  UNIQUE(file_id,version_no), UNIQUE(id,file_id)
) STRICT;
CREATE INDEX ix_versions_hash ON file_versions(sha256,byte_size) WHERE sha256 IS NOT NULL;
CREATE INDEX ix_versions_file ON file_versions(file_id,version_no DESC);
-- Enlace opcional al registro historico; garantiza que la version pertenece al archivo.
CREATE TRIGGER validate_current_version_insert BEFORE INSERT ON files
WHEN NEW.current_version_id IS NOT NULL
BEGIN SELECT RAISE(ABORT,'Asignar current_version_id tras insertar el archivo'); END;
CREATE TRIGGER validate_current_version_update BEFORE UPDATE OF current_version_id ON files
WHEN NEW.current_version_id IS NOT NULL AND NOT EXISTS
 (SELECT 1 FROM file_versions v WHERE v.id=NEW.current_version_id AND v.file_id=NEW.id)
BEGIN SELECT RAISE(ABORT,'Version ajena al archivo'); END;

CREATE TABLE ai_models (
  id TEXT PRIMARY KEY, family TEXT NOT NULL, model_name TEXT NOT NULL,
  model_version TEXT NOT NULL, runtime TEXT NOT NULL, hardware TEXT NOT NULL
    CHECK(hardware IN ('NPU','CPU','GPU','unknown')),
  installed_at TEXT, enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0,1)),
  UNIQUE(family,model_name,model_version,runtime,hardware)
) STRICT;

CREATE TABLE analysis_runs (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  started_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')), finished_at TEXT,
  mode TEXT NOT NULL CHECK(mode IN ('incremental','full','manual')),
  status TEXT NOT NULL CHECK(status IN ('running','completed','cancelled','failed')),
  scanned_count INTEGER NOT NULL DEFAULT 0 CHECK(scanned_count>=0),
  analyzed_count INTEGER NOT NULL DEFAULT 0 CHECK(analyzed_count>=0),
  failed_count INTEGER NOT NULL DEFAULT 0 CHECK(failed_count>=0), error_text TEXT
) STRICT;
CREATE INDEX ix_runs_ws_started ON analysis_runs(workspace_id,started_at DESC);

CREATE TABLE file_analyses (
  id TEXT PRIMARY KEY, version_id TEXT NOT NULL REFERENCES file_versions(id) ON DELETE RESTRICT,
  run_id TEXT REFERENCES analysis_runs(id) ON DELETE SET NULL,
  model_id TEXT REFERENCES ai_models(id) ON DELETE SET NULL,
  extractor_version TEXT NOT NULL, classifier_version TEXT NOT NULL,
  status TEXT NOT NULL CHECK(status IN ('completed','partial','failed','unsupported')),
  document_kind TEXT CHECK(document_kind IN ('template','completed','mixed','unknown')),
  text_available INTEGER NOT NULL DEFAULT 0 CHECK(text_available IN (0,1)),
  page_count INTEGER CHECK(page_count>=0), sheet_count INTEGER CHECK(sheet_count>=0),
  summary_redacted TEXT, error_code TEXT, confidence REAL CHECK(confidence BETWEEN 0 AND 1),
  analyzed_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  UNIQUE(version_id,extractor_version,classifier_version)
) STRICT;
CREATE INDEX ix_analyses_version ON file_analyses(version_id,analyzed_at DESC);

CREATE TABLE classification_suggestions (
  id TEXT PRIMARY KEY, analysis_id TEXT NOT NULL REFERENCES file_analyses(id) ON DELETE RESTRICT,
  category_id TEXT NOT NULL REFERENCES categories(id) ON DELETE RESTRICT,
  rank INTEGER NOT NULL CHECK(rank>0), confidence REAL CHECK(confidence BETWEEN 0 AND 1),
  reason_redacted TEXT, proposed_name TEXT, proposed_relative_path TEXT,
  UNIQUE(analysis_id,rank), UNIQUE(analysis_id,category_id)
) STRICT;
CREATE INDEX ix_suggestions_category ON classification_suggestions(category_id);

-- Una decision por version analizada; el usuario prevalece sobre la IA.
CREATE TABLE classification_decisions (
  id TEXT PRIMARY KEY, analysis_id TEXT NOT NULL UNIQUE REFERENCES file_analyses(id) ON DELETE RESTRICT,
  category_id TEXT NOT NULL REFERENCES categories(id) ON DELETE RESTRICT,
  decision_source TEXT NOT NULL CHECK(decision_source IN ('user','rule','ai_approved')),
  document_kind TEXT CHECK(document_kind IN ('template','completed','mixed','unknown')),
  approved_name TEXT, approved_relative_path TEXT,
  approved_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
) STRICT;
CREATE INDEX ix_decisions_category ON classification_decisions(category_id);

CREATE TABLE tags (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  code TEXT NOT NULL, name TEXT NOT NULL, UNIQUE(workspace_id,code)
) STRICT;
CREATE TABLE file_tags (
  file_id TEXT NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  tag_id TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
  PRIMARY KEY(file_id,tag_id)
) WITHOUT ROWID;
CREATE INDEX ix_file_tags_tag ON file_tags(tag_id);

-- Los duplicados potenciales no se eliminan: se registran para revision.
CREATE TABLE duplicate_candidates (
  id TEXT PRIMARY KEY, left_version_id TEXT NOT NULL REFERENCES file_versions(id) ON DELETE RESTRICT,
  right_version_id TEXT NOT NULL REFERENCES file_versions(id) ON DELETE RESTRICT,
  detection_method TEXT NOT NULL CHECK(detection_method IN ('sha256','similarity')),
  similarity REAL CHECK(similarity BETWEEN 0 AND 1),
  status TEXT NOT NULL DEFAULT 'pending' CHECK(status IN ('pending','ignored','confirmed')),
  detected_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  CHECK(left_version_id < right_version_id), UNIQUE(left_version_id,right_version_id,detection_method)
) STRICT;

CREATE TABLE operations (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  operation_type TEXT NOT NULL CHECK(operation_type IN ('organize','restore','rename','backup')),
  status TEXT NOT NULL CHECK(status IN ('planned','running','completed','partial','failed','reverted')),
  created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  completed_at TEXT, rollback_of_id TEXT REFERENCES operations(id) ON DELETE RESTRICT,
  notes TEXT
) STRICT;
CREATE INDEX ix_operations_ws_date ON operations(workspace_id,created_at DESC);

CREATE TABLE operation_items (
  id TEXT PRIMARY KEY, operation_id TEXT NOT NULL REFERENCES operations(id) ON DELETE RESTRICT,
  file_id TEXT NOT NULL REFERENCES files(id) ON DELETE RESTRICT,
  version_id TEXT REFERENCES file_versions(id) ON DELETE RESTRICT,
  source_path TEXT NOT NULL, destination_path TEXT NOT NULL, backup_path TEXT,
  action TEXT NOT NULL CHECK(action IN ('copy','move','rename','restore','backup')),
  status TEXT NOT NULL CHECK(status IN ('planned','running','completed','failed','reverted','skipped')),
  source_sha256 TEXT, destination_sha256 TEXT,
  error_text TEXT, performed_at TEXT,
  UNIQUE(operation_id,file_id,action,source_path)
) STRICT;
CREATE INDEX ix_operation_items_operation ON operation_items(operation_id,status);
CREATE INDEX ix_operation_items_file ON operation_items(file_id);

-- Cola recuperable tras cerrar la aplicacion. Dedupl. tareas activas en servicio de cola.
CREATE TABLE jobs (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  kind TEXT NOT NULL CHECK(kind IN ('scan','extract','classify','organize','verify')),
  status TEXT NOT NULL CHECK(status IN ('queued','running','done','failed','cancelled')),
  priority INTEGER NOT NULL DEFAULT 0, attempts INTEGER NOT NULL DEFAULT 0 CHECK(attempts>=0),
  created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')), started_at TEXT, finished_at TEXT,
  error_text TEXT
) STRICT;
CREATE INDEX ix_jobs_schedule ON jobs(status,priority DESC,created_at);
CREATE TABLE job_items (
  id TEXT PRIMARY KEY, job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
  file_id TEXT REFERENCES files(id) ON DELETE RESTRICT,
  version_id TEXT REFERENCES file_versions(id) ON DELETE RESTRICT,
  status TEXT NOT NULL DEFAULT 'queued' CHECK(status IN ('queued','running','done','failed','skipped')),
  detail TEXT, UNIQUE(job_id,file_id,version_id)
) STRICT;

CREATE TABLE classification_examples (
  id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE RESTRICT,
  decision_id TEXT NOT NULL UNIQUE REFERENCES classification_decisions(id) ON DELETE RESTRICT,
  feature_signature TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  enabled INTEGER NOT NULL DEFAULT 1 CHECK(enabled IN (0,1))
) STRICT;
CREATE INDEX ix_examples_ws ON classification_examples(workspace_id,feature_signature);

CREATE TABLE audit_events (
  id INTEGER PRIMARY KEY, workspace_id TEXT REFERENCES workspaces(id) ON DELETE RESTRICT,
  file_id TEXT REFERENCES files(id) ON DELETE SET NULL,
  operation_id TEXT REFERENCES operations(id) ON DELETE SET NULL,
  event_type TEXT NOT NULL, event_time TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
  detail_json TEXT CHECK(detail_json IS NULL OR json_valid(detail_json))
) STRICT;
CREATE INDEX ix_audit_ws_date ON audit_events(workspace_id,event_time DESC);


-- Integridad entre espacios de trabajo: FK simples no bastan para estas relaciones.
CREATE TRIGGER tr_folder_parent_scope BEFORE INSERT ON folders
WHEN NEW.parent_id IS NOT NULL AND NOT EXISTS
(SELECT 1 FROM folders WHERE id=NEW.parent_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Carpeta principal de otro espacio'); END;
CREATE TRIGGER tr_folder_parent_scope_update BEFORE UPDATE OF parent_id,workspace_id ON folders
WHEN NEW.parent_id IS NOT NULL AND NOT EXISTS
(SELECT 1 FROM folders WHERE id=NEW.parent_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Carpeta principal de otro espacio'); END;
CREATE TRIGGER tr_category_parent_scope BEFORE INSERT ON categories
WHEN NEW.parent_id IS NOT NULL AND NOT EXISTS
(SELECT 1 FROM categories WHERE id=NEW.parent_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Categoria principal de otro espacio'); END;
CREATE TRIGGER tr_category_parent_scope_update BEFORE UPDATE OF parent_id,workspace_id ON categories
WHEN NEW.parent_id IS NOT NULL AND NOT EXISTS
(SELECT 1 FROM categories WHERE id=NEW.parent_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Categoria principal de otro espacio'); END;
CREATE TRIGGER tr_file_folder_scope BEFORE INSERT ON files
WHEN NOT EXISTS (SELECT 1 FROM folders WHERE id=NEW.folder_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Carpeta de otro espacio'); END;
CREATE TRIGGER tr_file_folder_scope_update BEFORE UPDATE OF folder_id,workspace_id ON files
WHEN NOT EXISTS (SELECT 1 FROM folders WHERE id=NEW.folder_id AND workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Carpeta de otro espacio'); END;
CREATE TRIGGER tr_decision_category_scope BEFORE INSERT ON classification_decisions
WHEN NOT EXISTS (
 SELECT 1 FROM file_analyses a JOIN file_versions v ON a.version_id=v.id
 JOIN files f ON v.file_id=f.id JOIN categories c ON c.id=NEW.category_id
 WHERE a.id=NEW.analysis_id AND c.workspace_id=f.workspace_id)
BEGIN SELECT RAISE(ABORT,'Categoria de otro espacio'); END;
CREATE TRIGGER tr_suggestion_category_scope BEFORE INSERT ON classification_suggestions
WHEN NOT EXISTS (
 SELECT 1 FROM file_analyses a JOIN file_versions v ON a.version_id=v.id
 JOIN files f ON v.file_id=f.id JOIN categories c ON c.id=NEW.category_id
 WHERE a.id=NEW.analysis_id AND c.workspace_id=f.workspace_id)
BEGIN SELECT RAISE(ABORT,'Sugerencia en otro espacio'); END;
CREATE TRIGGER tr_file_tag_scope BEFORE INSERT ON file_tags
WHEN NOT EXISTS (
 SELECT 1 FROM files f JOIN tags t ON t.workspace_id=f.workspace_id
 WHERE f.id=NEW.file_id AND t.id=NEW.tag_id)
BEGIN SELECT RAISE(ABORT,'Etiqueta de otro espacio'); END;
CREATE TRIGGER tr_operation_item_scope BEFORE INSERT ON operation_items
WHEN NOT EXISTS (
 SELECT 1 FROM operations o JOIN files f ON f.workspace_id=o.workspace_id
 WHERE o.id=NEW.operation_id AND f.id=NEW.file_id)
BEGIN SELECT RAISE(ABORT,'Operacion de otro espacio'); END;
CREATE TRIGGER tr_operation_version_scope BEFORE INSERT ON operation_items
WHEN NEW.version_id IS NOT NULL AND NOT EXISTS
(SELECT 1 FROM file_versions v WHERE v.id=NEW.version_id AND v.file_id=NEW.file_id)
BEGIN SELECT RAISE(ABORT,'Version ajena al documento'); END;
CREATE TRIGGER tr_example_scope BEFORE INSERT ON classification_examples
WHEN NOT EXISTS (
 SELECT 1 FROM classification_decisions d JOIN file_analyses a ON a.id=d.analysis_id
 JOIN file_versions v ON v.id=a.version_id JOIN files f ON f.id=v.file_id
 WHERE d.id=NEW.decision_id AND f.workspace_id=NEW.workspace_id)
BEGIN SELECT RAISE(ABORT,'Ejemplo de otro espacio'); END;

COMMIT;
