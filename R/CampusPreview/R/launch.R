#' Open the workspace preview in RStudio
#' @export
open_workspace_preview <- function() {
  debug <- identical(Sys.getenv("CAMPUSSTUDIO_DEBUG"), "1")
  viewer <- getOption("viewer")
  if (!is.function(viewer)) stop("Open this addin from the RStudio desktop IDE.")

  root <- if (nzchar(Sys.getenv("CAMPUSSTUDIO_DATA_DIR"))) {
    Sys.getenv("CAMPUSSTUDIO_DATA_DIR")
  } else if (.Platform$OS.type == "windows") {
    file.path(Sys.getenv("LOCALAPPDATA"), "CampusStudio")
  } else {
    file.path(path.expand("~"), "Library", "Application Support", "CampusStudio")
  }
  dir.create(root, recursive = TRUE, showWarnings = FALSE)
  names <- head(ls(envir = .GlobalEnv), 40L)
  rows <- lapply(names, function(name) {
    if (bindingIsActive(name, .GlobalEnv)) return(c(name, "active binding", ""))
    value <- try(get(name, envir = .GlobalEnv, inherits = FALSE), silent = TRUE)
    if (inherits(value, "try-error")) return(c(name, "unavailable", ""))
    type <- paste(head(class(value), 2L), collapse = ", ")
    size <- if (!is.null(dim(value))) paste(dim(value), collapse = " × ") else as.character(length(value))
    c(name, type, size)
  })
  if (length(rows)) {
    table <- do.call(rbind, rows)
    table[] <- gsub("[\r\n\t]", " ", table)
    write.table(table, file.path(root, "workspace-preview.tsv"), sep = "\t",
                row.names = FALSE, col.names = FALSE, quote = FALSE, fileEncoding = "UTF-8")
  } else {
    writeLines(character(), file.path(root, "workspace-preview.tsv"))
  }

  server <- if (.Platform$OS.type == "windows") {
    system.file("server", "windows", "CampusStudio.Server.exe", package = "CampusPreview")
  } else {
    machine <- Sys.info()[["machine"]]
    arch <- if (!is.null(machine) && grepl("arm|aarch", machine, ignore.case = TRUE)) "osx-arm64" else "osx-x64"
    system.file("server", "mac", arch, "CampusStudio.Server", package = "CampusPreview")
  }
  if (!nzchar(server) || !file.exists(server)) stop("Local preview component is missing. Reinstall the package.")
  health <- function() {
    tryCatch({
      con <- suppressWarnings(socketConnection(host = "127.0.0.1", port = 5052L,
                                               open = "r+", blocking = TRUE, timeout = 1))
      on.exit(close(con))
      writeLines(c("GET /health HTTP/1.0", "Host: 127.0.0.1:5052", "Connection: close", "", ""), con)
      flush(con)
      grepl("CampusStudio", paste(readLines(con, warn = FALSE), collapse = ""), fixed = TRUE)
    }, error = function(e) FALSE)
  }
  if (debug) message("Checking local preview service")
  if (!health()) {
    if (debug) message("Starting local preview service")
    if (.Platform$OS.type == "windows") {
      script <- system.file("server", "windows", "start-preview.ps1", package = "CampusPreview")
      system2("powershell.exe", c("-NoProfile", "-WindowStyle", "Hidden", "-File", shQuote(script)),
              wait = FALSE, stdout = FALSE, stderr = FALSE)
      if (debug) message("Launcher returned")
    } else {
      Sys.chmod(server, mode = "0755")
      system2(server, wait = FALSE, stdout = FALSE, stderr = FALSE)
    }
    for (attempt in seq_len(30L)) {
      Sys.sleep(0.2)
      if (debug) message("Health check ", attempt)
      if (health()) break
    }
    if (!health()) stop("The local preview component did not start.")
  }
  token_path <- file.path(root, "viewer-token")
  if (!file.exists(token_path)) stop("The local preview token is missing.")
  token <- readLines(token_path, n = 1L, warn = FALSE)
  viewer(paste0("http://127.0.0.1:5052/open?access=", URLencode(token, reserved = TRUE)))
  invisible(NULL)
}
