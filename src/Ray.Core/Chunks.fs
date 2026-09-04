namespace Ray.Core

module Chunks =
    type Chunk =
        { Index: int
          Offset: int64
          Length: int64
          Completed: bool }

    let split (total: int64) (chunkSize: int) =
        if total <= 0L then
            []
        else
            let size = int64 (max chunkSize 1)

            [ let mutable offset = 0L
              let mutable idx = 0

              while offset < total do
                  let len = min size (total - offset)

                  yield
                      { Index = idx
                        Offset = offset
                        Length = len
                        Completed = false }

                  offset <- offset + len
                  idx <- idx + 1 ]
