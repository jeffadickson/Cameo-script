global record DecodeError
   enum Kind
      "syntax" "type_mismatch" "missing_field" "invalid_enum" "invalid_value"
   end
   kind: Kind
   path: string
   message: string
   -- What else is wrong with the same data, after this first fault; at most 49.
   others: List<DecodeError>
end

global record WrappedError
   userdata
   message: function(self): string
   cause: function(self): any
   unwrap: function(self): any
   kind: function(self): string
   is: function(self, any): boolean
   chain: function(self): List<string>
   metamethod __eq: function(WrappedError, WrappedError): boolean
end

global record Error
   wrap: function(string, any): WrappedError
   unwrap: function(any): any
   root: function(any): any
   is: function(any, any): boolean
   chain: function(any): List<string>
end

-- The checker supplies the expected Result type for direct constructor calls.
global record Result<T, E>
   userdata
   fromPair: function<U, F>(U, F): Result<U, F>
   ok: function<U, F>(U): Result<U, F>
   err: function<U, F>(F): Result<U, F>
   all: function<U, F>(List<Result<U, F>> | {Result<U, F>}): Result<List<U>, F>
   partition: function<U, F>(List<Result<U, F>> | {Result<U, F>}): List<U>, List<F>
   isOk: function(self): boolean
   isErr: function(self): boolean
   value: function(self): T
   issue: function(self): E
   unwrapOr: function(self, T): T
   unwrapOrElse: function(self, function(E): T): T
   map: function<U>(self, function(T): U): Result<U, E>
   mapErr: function<F>(self, function(E): F): Result<T, F>
   withContext: function(self, string): Result<T, WrappedError>
   andThen: function<U>(self, function(T): Result<U, E>): Result<U, E>
   orElse: function<F>(self, function(E): Result<T, F>): Result<T, F>
   tap: function(self, function(T)): Result<T, E>
   tapErr: function(self, function(E)): Result<T, E>
   metamethod __eq: function(Result<T, E>, Result<T, E>): boolean
end

global ok <const>: function(any): userdata
global err <const>: function(any): userdata

global record TaskScope
   userdata
   run: function<T>(function(TaskScope): T): Result<T, FutureError>
   run: function<T>(Context, function(TaskScope): T): Result<T, FutureError>
   joinAll: function<T>(function(TaskScope): T): Result<T, List<FutureError>>
   joinAll: function<T>(Context, function(TaskScope): T): Result<T, List<FutureError>>
   errGroup: function<T>(function(TaskScope): T): Result<T, FutureError>
   errGroup: function<T>(Context, function(TaskScope): T): Result<T, FutureError>
   ctx: function(self): Context
   spawn: function<T>(self, function(): T): Future<T>
end
