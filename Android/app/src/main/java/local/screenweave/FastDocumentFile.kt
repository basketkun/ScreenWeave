// Adapted from LocalSend c9c3e3fc, FastDocumentFile.kt (Apache-2.0).
// Keep provider errors and unknown sizes visible so no partial folder is offered.
package local.screenweave

import android.content.Context
import android.database.Cursor
import android.net.Uri
import android.provider.DocumentsContract

private const val MIME_TYPE_DIR = "vnd.android.document/directory"

/**
 * Similar to AndroidX/DocumentFile, but faster by querying all fields at once.
 */
internal class FastDocumentFile(
    private val context: Context,
    private val mime: String,
    val uri: Uri,
    val name: String,
    val size: Long,
    val lastModified: Long?,
) {
    val isDirectory: Boolean = mime == MIME_TYPE_DIR
    val isFile: Boolean = !isDirectory && mime.isNotBlank()

    fun listFiles(remaining:Int): List<FastDocumentFile> {
        val resolver = context.contentResolver
        val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(
            uri,
            DocumentsContract.getDocumentId(uri)
        )

        val results = mutableListOf<FastDocumentFile>()

        var cursor: Cursor? = null
        try {
            cursor = resolver.query(
                childrenUri,
                arrayOf(
                    DocumentsContract.Document.COLUMN_MIME_TYPE,
                    DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                    DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                    DocumentsContract.Document.COLUMN_SIZE,
                    DocumentsContract.Document.COLUMN_LAST_MODIFIED,
                ),
                null,
                null,
                null
            )
            checkNotNull(cursor)
            check(!cursor.extras.getBoolean(DocumentsContract.EXTRA_LOADING,false))
            while (cursor.moveToNext()) {
                require(results.size < remaining)
                results.add(
                    FastDocumentFile(
                        context = context,
                        mime = cursor.getString(0),
                        uri = DocumentsContract.buildDocumentUriUsingTree(
                            uri,
                            cursor.getString(1)
                        ),
                        name = cursor.getString(2),
                        size = if(cursor.isNull(3)) -1 else cursor.getLong(3),
                        lastModified = readLastModified(cursor, 4)
                    )
                )
            }
        } finally {
            try {
                cursor?.close()
            } catch (_: Exception) {}
        }
        return results
    }

    companion object {

        /**
         * Treats null, 0 (File.lastModified() errors) and negative sentinels as unknown.
         */
        private fun readLastModified(cursor: Cursor, columnIndex: Int): Long? {
            if (cursor.isNull(columnIndex)) {
                return null
            }
            return cursor.getLong(columnIndex).takeIf { it > 0L }
        }

        /**
         * Create a FastDocumentFile from a tree Uri.
         */
        fun fromTreeUri(context: Context, treeUri: Uri): FastDocumentFile {
            val documentId = when {
                DocumentsContract.isDocumentUri(
                    context,
                    treeUri
                ) -> DocumentsContract.getDocumentId(treeUri)
                else -> DocumentsContract.getTreeDocumentId(treeUri)
            }

            return FastDocumentFile(
                context = context,
                mime = "",
                uri = DocumentsContract.buildDocumentUriUsingTree(
                    treeUri,
                    documentId,
                ),
                name = "",
                size = 0,
                lastModified = null,
            )
        }

        fun fromDocumentUri(context: Context, documentUri: Uri): FastDocumentFile? {
            var cursor: Cursor? = null
            try {
                cursor = context.contentResolver.query(
                    documentUri,
                    arrayOf(
                        DocumentsContract.Document.COLUMN_MIME_TYPE,
                        DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                        DocumentsContract.Document.COLUMN_SIZE,
                        DocumentsContract.Document.COLUMN_LAST_MODIFIED,
                    ),
                    null,
                    null,
                    null
                )

                return if (cursor != null && cursor.moveToFirst()) {
                    FastDocumentFile(
                        context = context,
                        mime = cursor.getString(0),
                        uri = documentUri,
                        name = cursor.getString(1),
                        size = if(cursor.isNull(2)) -1 else cursor.getLong(2),
                        lastModified = readLastModified(cursor, 3),
                    )
                } else {
                    null
                }
            } catch (e: Exception) {
                return null
            } finally {
                try {
                    cursor?.close()
                } catch (_: Exception) {}
            }
        }
    }
}
