namespace Ray.Engine

open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Ray.Core

type ISessionSink =
    abstract AddBytes: int64 -> unit
    abstract SetDownloaded: int64 -> unit
    abstract SetTotal: int64 -> unit
    abstract SetFileName: string -> unit
    abstract SetSavePath: string -> unit
    abstract SetConnections: int -> unit
    abstract SetRate: int64 -> unit

type SessionContext =
    { Info: TaskInfo
      RequestContext: RequestContext
      FileNameOverride: string option
      ObserveChunks: (unit -> Chunks.Snapshot array) -> unit
      ResolveDestination: string -> string
      Settings: EngineSettings
      Store: TaskStore
      Http: HttpClient
      Limiter: BandwidthLimiter
      Gate: SemaphoreSlim
      Sink: ISessionSink
      Ct: CancellationToken }

type ProtocolHandler = SessionContext -> Task
