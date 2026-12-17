using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Malx_AI
{
    public sealed class WorkplaceSessionSnapshot
    {
        public string SessionTitle { get; set; } = "";
        public string ComputerUseGoal { get; set; } = "";
        public bool? ComputerUseActive { get; set; }
        public string ComputerUseSummary { get; set; } = "";
        public string ComputerUseApplication { get; set; } = "";
        public string ProjectFolderPath { get; set; } = "";
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public string CommandReviewMode { get; set; } = "AutoReview";
        public string ObjectiveText { get; set; } = "";
        public string ProjectCanvasText { get; set; } = "";
        public bool CloudModeEnabled { get; set; }
        public bool HybridLocalCouncilSelected { get; set; }
        public bool SingleModelMode { get; set; }
        public uint SingleModelContextSize { get; set; } = 8192;
        public WorkplaceCouncilModelDto SingleModel { get; set; } = new();
        public uint GlobalContextSize { get; set; } = 8192;
        public uint ArchitectContextSize { get; set; } = 8192;
        public uint BuilderContextSize { get; set; } = 8192;
        public uint CriticContextSize { get; set; } = 8192;
        public bool AutoOptimizeRoleContexts { get; set; } = true;
        public List<WorkplaceChatMessageDto> ChatCards { get; set; } = new();
        /// <summary>The session's long goal (/goal), if any. A goal that was working is restored paused.</summary>
        public WorkplaceGoalState? Goal { get; set; }
        public List<WorkplaceDocumentDto> Documents { get; set; } = new();
        /// <summary>
        /// Stable identity for the durable, project-owned attachment store.  One Workplace
        /// session maps to one knowledge base, so attachments never leak into another chat.
        /// </summary>
        public string ProjectKnowledgeBaseId { get; set; } = "";
        public List<WorkplaceChatMessageDto> SystemNotifications { get; set; } = new();
        public List<CouncilTaskHistoryEntry> TaskHistory { get; set; } = new();
        public List<ModelPerformanceLogEntry> PerformanceLog { get; set; } = new();
        public bool IsRunStateIsolated { get; set; }
        public Dictionary<string, WorkplaceCouncilModelDto> CouncilModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int CompletedCouncilRunCount { get; set; }
        public string LastSandboxOutput { get; set; } = "";
        public string LastFinalOutput { get; set; } = "";
        public string LastConfidenceLabel { get; set; } = "Moderate Confidence";
        public string CanvasDiffBaseSource { get; set; } = "";
        public string CanvasDiffCurrentSource { get; set; } = "";
        public int CanvasDiffAdditionCount { get; set; }
        public int CanvasDiffRemovalCount { get; set; }
        public ConnectedWorkspaceState ConnectedWorkspace { get; set; } = new();
        /// <summary>Provider-reported prompt size of the last model turn (0/null = never measured).</summary>
        public int? LastMeasuredPromptTokens { get; set; }
        public int LastMeasuredCompletionTokens { get; set; }
        public DateTime? LastMeasuredAt { get; set; }
        public string? LastMeasuredModelId { get; set; }
        /// <summary>Estimated conversation size when the measurement was taken; what has been added since is measured against it.</summary>
        public int LastMeasuredHistoryTokens { get; set; }
        public DateTime SavedAt { get; set; } = DateTime.Now;
    }

    public sealed class WorkplaceChatMessageDto
    {
        public string Role { get; set; } = "system";
        public string Content { get; set; } = "";
        public DateTime Timestamp { get; set; }
        public List<string> AttachedImagePaths { get; set; } = new();
        public List<WorkplaceFileChange> FileChanges { get; set; } = new();
        /// <summary>Model name shown in an agent card's header; null for other roles and older sessions.</summary>
        public string? ModelLabel { get; set; }
        /// <summary>On a user message that started an agent run: the run's undo record folder (its checkpoint).</summary>
        public string? CheckpointRoot { get; set; }
        /// <summary>The model's reasoning during the run, when it returned any; null for older sessions.</summary>
        public string? Thinking { get; set; }
    }

    public sealed class WorkplaceDocumentDto
    {
        public string Name { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string Type { get; set; } = "";
        public string Info { get; set; } = "";
        public int ChunkCount { get; set; }
        public string MimeType { get; set; } = "";
        public string Base64Data { get; set; } = "";
        public bool IsImage { get; set; }
        public string Id { get; set; } = "";
        public string OriginalPath { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public string RetrievalKey { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public string IndexStatus { get; set; } = "";
    }

    public sealed class WorkplaceCouncilModelDto
    {
        public string ModelPath { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Format { get; set; } = "ChatML";
        public bool UseCloud { get; set; }
        public string CloudModelId { get; set; } = OpenRouterChatService.WorkplaceCouncilDefaultModelId;
    }

    public sealed class WorkplaceSessionPersistence
    {
        private static readonly string SessionFolder = AppDataPaths.ChatHistory;
        private const string SessionFile = "workplace_session.json";

        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
        public string LastLoadStatusMessage { get; private set; } = string.Empty;
        public bool LastLoadRecovered { get; private set; }

        public void Save(WorkplaceSessionSnapshot snapshot)
        {
            Directory.CreateDirectory(SessionFolder);
            string path = Path.Combine(SessionFolder, SessionFile);
            string json = JsonSerializer.Serialize(snapshot, WriteOptions);
            AtomicFileWriter.WriteAllText(path, json);
        }

        public WorkplaceSessionSnapshot? Load()
        {
            string path = Path.Combine(SessionFolder, SessionFile);
            var result = JsonPersistenceRecovery.Load<WorkplaceSessionSnapshot>(path);
            LastLoadStatusMessage = result.StatusMessage;
            LastLoadRecovered = result.WasRecovered;
            return result.Value;
        }

        public string ExportArtifacts(string baseName, string architect, string builder, string criticRaw, CriticReport criticReport, string sandboxOutput, string finalOutput)
        {
            string safeName = string.IsNullOrWhiteSpace(baseName) ? "run" : MakeSafe(baseName);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string folder = Path.Combine(AppDataPaths.ChatHistory, "WorkplaceExports", $"{safeName}_{stamp}");
            Directory.CreateDirectory(folder);

            File.WriteAllText(Path.Combine(folder, "architect.txt"), architect ?? "");
            File.WriteAllText(Path.Combine(folder, "builder.txt"), builder ?? "");
            File.WriteAllText(Path.Combine(folder, "critic_raw.txt"), criticRaw ?? "");
            File.WriteAllText(Path.Combine(folder, "sandbox.txt"), sandboxOutput ?? "");
            File.WriteAllText(Path.Combine(folder, "final_output.txt"), finalOutput ?? "");
            File.WriteAllText(Path.Combine(folder, "critic_contract.json"), JsonSerializer.Serialize(criticReport ?? new CriticReport(), WriteOptions));

            return folder;
        }

        private static string MakeSafe(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }

            return name.Length > 40 ? name[..40] : name;
        }
    }
}
