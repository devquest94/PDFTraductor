using System.Text.Json.Nodes;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PDFTraductor.Api.Swagger;

public sealed class TranslationOpenApiFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var actionName = context.MethodInfo?.Name ?? string.Empty;
        var groupName = context.MethodInfo?.DeclaringType?.Name ?? string.Empty;

        ApplyDefaults(operation, actionName);

        if (string.Equals(groupName, "TranslationEndpoints", StringComparison.Ordinal))
        {
            switch (actionName)
            {
                case "CreateTranslationAsync":
                    ApplyCreateTranslation(operation, context);
                    break;
                case "GetTranslationAsync":
                    ApplyGetTranslation(operation, context);
                    break;
                case "ResumeTranslationAsync":
                    ApplyResumeTranslation(operation, context);
                    break;
                case "DownloadTranslationAsync":
                case "CancelTranslationAsync":
                case "DeleteTranslationAsync":
                    ApplyIdParameterAsUuid(operation, context);
                    break;
            }
        }
        else if (string.Equals(groupName, "HealthEndpoints", StringComparison.Ordinal))
        {
            ApplyHealthEndpoint(operation);
        }
    }

    private static void ApplyDefaults(OpenApiOperation operation, string actionName)
    {
        operation.Summary ??= actionName switch
        {
            "CreateTranslationAsync" => "Upload a PDF and queue a translation.",
            "GetTranslationAsync" => "Get translation job status.",
            "DownloadTranslationAsync" => "Download the translated PDF.",
            "CancelTranslationAsync" => "Cancel a queued or running translation.",
            "ResumeTranslationAsync" => "Re-queue an existing translation job.",
            "DeleteTranslationAsync" => "Delete the translation job and its files.",
            "GetHealthAsync" => "Check PDFTraductor dependencies and MiniMax configuration.",
            _ => null
        };

        operation.Description ??= operation.Summary;
    }

    private static void ApplyGetTranslation(OpenApiOperation operation, OperationFilterContext context)
    {
        ApplyIdParameterAsUuid(operation, context);
        operation.Responses ??= new OpenApiResponses();
        operation.Responses.Clear();

        operation.Responses.Add("200", new OpenApiResponse
        {
            Description = "Translation job view (includes chunk aggregates when chunking was applied).",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = BuildTranslationJobViewSchema()
                }
            }
        });
        operation.Responses.Add("404", ProblemResponse("Job not found."));
    }

    private static void ApplyResumeTranslation(OpenApiOperation operation, OperationFilterContext context)
    {
        ApplyIdParameterAsUuid(operation, context);

        operation.Parameters ??= new List<IOpenApiParameter>();
        var confirmIndex = -1;
        for (var i = 0; i < operation.Parameters.Count; i++)
        {
            if (string.Equals(operation.Parameters[i].Name, "confirm", StringComparison.OrdinalIgnoreCase))
            {
                confirmIndex = i;
                break;
            }
        }

        var confirmSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Boolean,
            Default = JsonValue.Create(false)
        };
        var confirmDescription = "Set to true to requeue a Cancelled job. Required (with 409 otherwise) when the previous status is Cancelled.";

        if (confirmIndex >= 0)
        {
            var existing = operation.Parameters[confirmIndex] as OpenApiParameter;
            if (existing is not null)
            {
                existing.Description = confirmDescription;
                existing.Schema = confirmSchema;
                existing.Required = false;
                existing.In = ParameterLocation.Query;
                operation.Parameters[confirmIndex] = existing;
            }
        }
        else
        {
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "confirm",
                In = ParameterLocation.Query,
                Required = false,
                Description = confirmDescription,
                Schema = confirmSchema
            });
        }

        operation.Responses ??= new OpenApiResponses();
        operation.Responses.Clear();

        operation.Responses.Add("202", new OpenApiResponse
        {
            Description = "Job requeued and pending processing.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
                            ["status"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Always \"Queued\" after a successful resume." },
                            ["fileName"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String }
                        },
                        Required = new HashSet<string> { "id", "status", "fileName" }
                    }
                }
            }
        });
        operation.Responses.Add("200", new OpenApiResponse
        {
            Description = "Idempotent: the job is already Completed and no requeue is performed.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
                            ["status"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["fileName"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String }
                        }
                    }
                }
            }
        });
        operation.Responses.Add("404", ProblemResponse("Job not found."));
        operation.Responses.Add("409", ProblemResponse("Job is already queued or processing (409 AlreadyActive). Or, the job is Cancelled and the request did not include confirm=true (409 ResumeRequiresConfirm)."));
    }

    private static OpenApiResponse ProblemResponse(string description)
    {
        return new OpenApiResponse
        {
            Description = description,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String }
                        }
                    }
                }
            }
        };
    }

    private static OpenApiSchema BuildTranslationJobViewSchema()
    {
        var props = new Dictionary<string, IOpenApiSchema>
        {
            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid", Description = "GUID of the translation job." },
            ["status"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Queued | Processing | Completed | Failed | Cancelled." },
            ["fileName"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Sanitized name used for the final download." },
            ["sourceLanguage"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["targetLanguage"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["pages"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "User-supplied page subset (e.g. \"1-3,5\")." },
            ["createdAt"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
            ["startedAt"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
            ["completedAt"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
            ["outputFileName"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Renamed single-language PDF produced when the job is Completed." },
            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Last failure or cancellation detail." },

            ["chunkingEnabled"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Whether chunking was enabled in the persisted config snapshot. Null when the snapshot is absent (job never processed)." },
            ["chunkSizePages"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Chunk size from the persisted config snapshot." },
            ["totalChunks"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Total chunks planned by the chunked engine. Null when chunking was not applied." },
            ["completedChunks"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Chunks that finished successfully. 0 when chunking was not applied." },
            ["failedChunks"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Chunks that exhausted retries or hit a fatal error." },
            ["cancelledChunks"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Chunks that were cancelled (by operator or shutdown) and not yet retried." },
            ["currentChunk"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "1-based index of the chunk currently processing." },
            ["requestedPages"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Resolved page count the user originally asked to translate." },
            ["completedPages"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Sum of PageCount across Completed chunks (does not include work in progress within a chunk)." },
            ["overallProgressPercent"] = new OpenApiSchema { Type = JsonSchemaType.Number, Format = "double", Description = "0-100 percentage of requested pages translated so far." },
            ["activeProcessingElapsedMs"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Description = "Milliseconds spent actively running pdf2zh subprocesses across all attempts." },
            ["mergeElapsedMs"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Description = "Milliseconds spent merging chunk outputs into the final PDF." },
            ["sliceElapsedMs"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Description = "Milliseconds spent producing the per-chunk physical PDF slices." },
            ["retriedChunks"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Total number of chunk-level retry attempts executed." },
            ["chunkingApplied"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "True when the chunked engine actually created chunks for this job." },
            ["physicalSlicesCreated"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32", Description = "Number of per-chunk physical PDF slices written to disk." }
        };

        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "Snapshot of the job. Chunk-related fields are populated only when chunking has been applied (or a snapshot from a prior run exists).",
            Properties = props,
            Required = new HashSet<string>
            {
                "id", "status", "fileName", "sourceLanguage", "targetLanguage",
                "createdAt", "completedChunks", "failedChunks", "cancelledChunks",
                "completedPages", "overallProgressPercent",
                "activeProcessingElapsedMs", "mergeElapsedMs", "sliceElapsedMs",
                "retriedChunks", "chunkingApplied", "physicalSlicesCreated"
            }
        };
    }

    private static void ApplyIdParameterAsUuid(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        for (var i = 0; i < operation.Parameters.Count; i++)
        {
            var parameter = operation.Parameters[i];
            if (!string.Equals(parameter.Name, "id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var concrete = parameter as OpenApiParameter ?? new OpenApiParameter
            {
                Name = parameter.Name,
                In = parameter.In ?? ParameterLocation.Path,
                Description = parameter.Description,
                Required = parameter.Required,
                Schema = parameter.Schema,
                Example = parameter.Example
            };

            concrete.Description ??= "GUID identifier of the translation job.";
            var idSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Format = "uuid",
                Description = "GUID identifier of the translation job."
            };
            concrete.Schema = idSchema;
            concrete.Required = true;
            concrete.In = ParameterLocation.Path;
            concrete.Example = null;

            operation.Parameters[i] = concrete;
            break;
        }
    }

    private static void ApplyHealthEndpoint(OpenApiOperation operation)
    {
        operation.Responses ??= new OpenApiResponses();

        if (!operation.Responses.ContainsKey("200"))
        {
            operation.Responses.Add("200", new OpenApiResponse
            {
                Description = "Health status of the service.",
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType
                    {
                        Schema = HealthSchema()
                    }
                }
            });
        }
    }

private static OpenApiSchema HealthSchema()
    {
        var schema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "Snapshot of dependencies and MiniMax configuration.",
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["status"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Overall health (\"Healthy\" or \"Degraded\")." },
                ["pdfMathTranslate"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Whether pdf2zh was found on PATH." },
                ["miniMaxConfigured"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Whether MINIMAX_API_KEY is present in the environment." },
                ["miniMaxModelName"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "The model currently configured for translation." },
                ["miniMaxModelVerified"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Whether MiniMax /models was reachable (false if the network probe was inconclusive)." },
                ["miniMaxModelAvailable"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Whether the configured model is whitelisted for the Subscription Key." },
                ["miniMaxVerificationMessage"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Diagnostic message from the MiniMax verification probe." },
                ["pdf2ZhExecutable"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Resolved path or name used to invoke pdf2zh." }
            }
        };
        return schema;
    }

    private static void ApplyCreateTranslation(OpenApiOperation operation, OperationFilterContext context)
    {
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Description = "Multipart form upload. The stream is consumed with MultipartReader; no bufferization of the file in memory.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["multipart/form-data"] = new OpenApiMediaType
                {
                    Schema = BuildCreateTranslationSchema()
                }
            }
        };

        operation.Parameters?.Clear();

        operation.Responses ??= new OpenApiResponses();
        operation.Responses.Clear();

        operation.Responses.Add("202", new OpenApiResponse
        {
            Description = "Translation accepted and queued.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["id"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid", Description = "GUID of the queued translation job." },
                            ["status"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Always \"Queued\" at this point." },
                            ["fileName"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Sanitized original file name used for the final download." }
                        },
                        Required = new HashSet<string> { "id", "status", "fileName" }
                    }
                }
            }
        });

        operation.Responses.Add("400", new OpenApiResponse
        {
            Description = "Bad request (missing file, invalid PDF, missing Subscription Key, model not available, malformed multipart).",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Machine-readable error code (e.g. missing_file, bad_magic_number, MissingApiKey, ModelUnavailable, MalformedMultipart)." },
                            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Human-readable detail." }
                        }
                    }
                }
            }
        });

        operation.Responses.Add("413", new OpenApiResponse
        {
            Description = "Payload Too Large — the PDF exceeds MaxPdfSizeMB or Kestrel's MaxRequestBodySize.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String }
                        }
                    }
                }
            }
        });

        operation.Responses.Add("415", new OpenApiResponse
        {
            Description = "Unsupported Media Type — the request Content-Type must be multipart/form-data with a valid boundary.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                            ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String }
                        }
                    }
                }
            }
        });
    }

    private static OpenApiSchema BuildCreateTranslationSchema()
    {
        var fileSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Format = "binary",
            Description = "PDF file to translate."
        };

        var sourceSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Description = "Source language code.",
            Default = JsonValue.Create("en")
        };

        var targetSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Description = "Target language code.",
            Default = JsonValue.Create("es")
        };

        var pagesSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Description = "Optional page range accepted by pdf2zh. Examples: 1-10, 1-3,5, 20-30.",
            Example = JsonValue.Create("1-10")
        };

        var schema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Description = "Multipart upload payload."
        };
        schema.Required = new HashSet<string> { "file" };
        schema.Properties = new Dictionary<string, IOpenApiSchema>
        {
            ["file"] = fileSchema,
            ["sourceLanguage"] = sourceSchema,
            ["targetLanguage"] = targetSchema,
            ["pages"] = pagesSchema
        };

        return schema;
    }
}
